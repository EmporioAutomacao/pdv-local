using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using SyncAgent.Contracts;
using SyncAgent.Persistence;
using SyncAgent.Provisioning;

namespace SyncAgent.Collectors;

/// <summary>
/// Atualizacao automatica das views <c>sync_export</c> (SyncAgent 1.6.64). Quando a versao
/// gravada no Arpa e menor que a embutida no agente e a conexao tem o usuario das views
/// (<see cref="ArpaDdlRunner.ViewsAutoRole"/>, criado uma vez pelo "Preparar views" manual),
/// o coletor recria as views sozinho, sem credencial DBA, e agenda o "Sincronizar tudo" que
/// a versao nova pedir (<see cref="ArpaDdlRunner.TiposParaReenviar(string?)"/>).
///
/// Falha nao derruba o ciclo: a conexao continua pausada com o aviso "Preparar views" e a
/// proxima tentativa da mesma versao so acontece depois de <see cref="IntervaloEntreTentativas"/>.
/// </summary>
public sealed class ArpaViewsAutoUpdater
{
    public static readonly TimeSpan IntervaloEntreTentativas = TimeSpan.FromMinutes(30);

    private readonly ILogger<ArpaViewsAutoUpdater> _logger;
    private readonly ArpaDdlRunner _ddlRunner;
    private readonly ArpaConnectionsStore _connectionsStore;
    private readonly LocalSyncStore _localStore;
    private readonly ConcurrentDictionary<string, (string? Versao, DateTimeOffset Em)> _tentativas = new(StringComparer.Ordinal);

    public ArpaViewsAutoUpdater(
        ILogger<ArpaViewsAutoUpdater> logger,
        ArpaDdlRunner ddlRunner,
        ArpaConnectionsStore connectionsStore,
        LocalSyncStore localStore)
    {
        _logger = logger;
        _ddlRunner = ddlRunner;
        _connectionsStore = connectionsStore;
        _localStore = localStore;
    }

    /// <summary>
    /// Tenta recriar as views da conexao. <see cref="ArpaViewsAutoResult.Tentou"/> false =
    /// atualizacao automatica desligada nesta conexao, outro "Preparar views" rodando ou
    /// tentativa recente da mesma versao (aguarda o intervalo).
    /// </summary>
    public async Task<ArpaViewsAutoResult> TentarAsync(
        string connectionId, string? versaoEmbutida, DateTimeOffset agoraUtc, CancellationToken cancellationToken)
    {
        var local = _connectionsStore.Get(connectionId);
        if (local is null || !local.ViewsAutoLigada)
        {
            return ArpaViewsAutoResult.NaoTentou("atualizacao automatica das views desligada nesta conexao");
        }

        if (!DeveTentar(connectionId, versaoEmbutida, agoraUtc))
        {
            return ArpaViewsAutoResult.NaoTentou("ultima tentativa automatica falhou ha pouco; nova tentativa em ate 30 min");
        }

        if (!await ArpaDdlRunner.PrepareViewsLock.WaitAsync(0, cancellationToken))
        {
            return ArpaViewsAutoResult.NaoTentou("outro Preparar views em execucao");
        }

        try
        {
            RegistrarTentativa(connectionId, versaoEmbutida, agoraUtc);
            var result = await _ddlRunner.AtualizarViewsAsync(
                local.Host, local.Port, local.Database, local.ViewsAutoUsername, local.ViewsAutoPassword,
                local.Username, cancellationToken);
            if (!result.Ok)
            {
                _logger.LogWarning("Atualizacao automatica das views da conexao '{Nome}' falhou: {Mensagem}", local.Nome, result.Message);
                return new ArpaViewsAutoResult(true, false, result.Message, []);
            }

            _tentativas.TryRemove(connectionId, out _);
            var tipos = ArpaDdlRunner.TiposParaReenviar(result.VersaoAnterior);
            await AgendarReenvioAsync(_localStore, connectionId, tipos, cancellationToken);
            _logger.LogInformation(
                "Views da conexao '{Nome}' atualizadas automaticamente ({Anterior} -> {Nova}); reenvio agendado: {Tipos}.",
                local.Nome, result.VersaoAnterior ?? "sem versao", versaoEmbutida, tipos.Count == 0 ? "nenhum" : string.Join(", ", tipos));
            return new ArpaViewsAutoResult(true, true, result.Message, tipos);
        }
        finally
        {
            ArpaDdlRunner.PrepareViewsLock.Release();
        }
    }

    /// <summary>Guarda a tentativa (a bem-sucedida e apagada logo depois).</summary>
    public void RegistrarTentativa(string connectionId, string? versaoEmbutida, DateTimeOffset agoraUtc)
        => _tentativas[connectionId] = (versaoEmbutida, agoraUtc);

    /// <summary>Mesma versao que falhou ha menos de <see cref="IntervaloEntreTentativas"/> = espera.</summary>
    public bool DeveTentar(string connectionId, string? versaoEmbutida, DateTimeOffset agoraUtc)
        => !_tentativas.TryGetValue(connectionId, out var ultima)
           || !string.Equals(ultima.Versao, versaoEmbutida, StringComparison.Ordinal)
           || agoraUtc - ultima.Em >= IntervaloEntreTentativas;

    private static string ChavePendente(string connectionId) => $"collector.arpa.{connectionId}.reenvio_pendente";

    /// <summary>
    /// Guarda os tipos a reenviar (somando aos ja pendentes). O coletor inicia o reenvio no
    /// proximo ciclo em que a conexao nao tiver outro "Sincronizar tudo" rodando
    /// (<see cref="IniciarReenvioPendenteAsync"/>).
    /// </summary>
    public static async Task AgendarReenvioAsync(
        LocalSyncStore localStore, string connectionId, IReadOnlyCollection<string> tipos, CancellationToken cancellationToken)
    {
        var validos = tipos.Where(t => SyncContractValues.EntityTypes.Contains(t)).ToList();
        if (validos.Count == 0)
        {
            return;
        }

        var atuais = LerTipos(await localStore.GetJsonStateAsync(ChavePendente(connectionId), cancellationToken));
        var todos = atuais.Concat(validos).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();
        await localStore.SetJsonStateAsync(
            ChavePendente(connectionId),
            new JsonObject { ["tipos"] = new JsonArray(todos.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()) },
            cancellationToken);
    }

    /// <summary>
    /// Inicia o "Sincronizar tudo" pendente da conexao (todo o historico, so os tipos
    /// agendados) quando nao ha outro em andamento. Devolve o job iniciado ou null.
    /// </summary>
    public static async Task<ArpaResyncJob?> IniciarReenvioPendenteAsync(
        LocalSyncStore localStore, string connectionId, DateTimeOffset agoraUtc, CancellationToken cancellationToken)
    {
        var tipos = LerTipos(await localStore.GetJsonStateAsync(ChavePendente(connectionId), cancellationToken));
        if (tipos.Count == 0 || await localStore.GetArpaResyncJobAsync(connectionId, cancellationToken) is not null)
        {
            return null;
        }

        var (fromUtc, toUtc) = ArpaResyncJob.ResolvePeriod("all", null, null, agoraUtc, TimeZoneInfo.Local);
        var generation = await localStore.BumpArpaResyncGenerationAsync(connectionId, cancellationToken);
        var job = new ArpaResyncJob
        {
            Generation = generation,
            Preset = "all",
            FromUtc = fromUtc,
            ToUtc = toUtc,
            EntityTypes = SyncContractValues.EntityTypes.Where(tipos.Contains).ToList(),
            StartedAtUtc = agoraUtc,
        };

        var existente = await localStore.TryStartArpaResyncJobAsync(connectionId, job, cancellationToken);
        if (existente is not null)
        {
            return null; // outro reenvio entrou antes: tenta no proximo ciclo
        }

        await localStore.SetJsonStateAsync(ChavePendente(connectionId), new JsonObject { ["tipos"] = new JsonArray() }, cancellationToken);
        return job;
    }

    private static List<string> LerTipos(JsonObject? estado)
        => estado?["tipos"] is JsonArray array
            ? array.Select(n => n?.GetValue<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList()
            : [];
}

public sealed record ArpaViewsAutoResult(bool Tentou, bool Ok, string Mensagem, IReadOnlyList<string> TiposReenvio)
{
    public static ArpaViewsAutoResult NaoTentou(string motivo) => new(false, false, motivo, []);
}
