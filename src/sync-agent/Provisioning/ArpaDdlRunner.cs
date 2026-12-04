using System.Reflection;
using System.Text.RegularExpressions;
using Npgsql;

namespace SyncAgent.Provisioning;

/// <summary>
/// Executa DDL de preparacao do Arpa (schema/views <c>sync_export</c> e usuario
/// read-only) a partir da aba Configuracoes &gt; Arpa. Usa uma credencial DBA
/// **transitoria** informada no formulario - nunca gravada, nunca logada.
/// </summary>
public sealed partial class ArpaDdlRunner
{
    private const string ViewsResourceName = "SyncAgent.Arpa.sync-export-views.sql";
    private static readonly string[] AllViewNames =
        ["produtos", "clientes", "estoque", "vendas", "financeiro", "compras", "cobranca", "plano_historico", "catalogos", "ordens_servico"];

    private readonly ILogger<ArpaDdlRunner> _logger;

    public ArpaDdlRunner(ILogger<ArpaDdlRunner> logger)
    {
        _logger = logger;
    }

    private static readonly Lazy<string?> EmbeddedViewsVersionLazy = new(() => ParseViewsVersion(LoadViewsScript()));

    /// <summary>
    /// Versao do script de views embutido (ultima instrucao do
    /// <c>infra/arpa/sync-export-views.sql</c>: <c>COMMENT ON SCHEMA sync_export IS
    /// 'ararasuite:sync_export_versao=X'</c>). O "Preparar views" grava essa marca no
    /// banco do Arpa; o coletor compara com <see cref="GetInstalledViewsVersionAsync"/>.
    /// </summary>
    public static string? EmbeddedViewsVersion => EmbeddedViewsVersionLazy.Value;

    /// <summary>Extrai a versao de um texto (o script ou o comentario gravado no schema).</summary>
    public static string? ParseViewsVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var matches = ViewsVersionRegex().Matches(text);
        return matches.Count == 0 ? null : matches[^1].Groups[1].Value;
    }

    /// <summary>
    /// Versao das views gravada no banco do Arpa (comentario do schema
    /// <c>sync_export</c>); <c>null</c> se o schema nao existe ou foi preparado antes da
    /// marca de versao (views antigas ou criadas a mao). Funciona com o usuario
    /// read-only: so le <c>pg_namespace</c>.
    /// </summary>
    public static async Task<string?> GetInstalledViewsVersionAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT obj_description(oid, 'pg_namespace') FROM pg_namespace WHERE nspname = 'sync_export'");
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return ParseViewsVersion(value as string);
    }

    /// <summary>
    /// Script unico e generico (<c>infra/arpa/sync-export-views.sql</c>, embutido)
    /// que introspecta o schema real do Arpa e cria as views sync_export.
    /// </summary>
    private static string LoadViewsScript()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ViewsResourceName)
            ?? throw new InvalidOperationException($"Recurso embutido nao encontrado: {ViewsResourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public async Task<ArpaTestResult> TestConnectionAsync(
        string host, int port, string database, string username, string password,
        bool needProdutos, bool needClientes, bool needEstoque, bool needVendas, bool needFinanceiro,
        bool needCompras, bool needCobranca, bool needPlanoHistorico,
        CancellationToken cancellationToken,
        bool needCatalogos = false,
        bool needOrdensServico = false)
    {
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(BuildConnectionString(host, port, database, username, password));
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);

            var views = new Dictionary<string, bool>();
            foreach (var (view, needed) in new[]
            {
                ("produtos", needProdutos), ("clientes", needClientes), ("estoque", needEstoque),
                ("vendas", needVendas), ("financeiro", needFinanceiro), ("compras", needCompras),
                ("cobranca", needCobranca), ("plano_historico", needPlanoHistorico),
                ("catalogos", needCatalogos),
                ("ordens_servico", needOrdensServico),
            })
            {
                if (!needed)
                {
                    continue;
                }

                await using var cmd = new NpgsqlCommand("SELECT to_regclass(@v) IS NOT NULL", conn);
                cmd.Parameters.AddWithValue("v", $"sync_export.{view}");
                views[view] = (bool)(await cmd.ExecuteScalarAsync(cancellationToken) ?? false);
            }

            var missing = views.Where(v => !v.Value).Select(v => $"sync_export.{v.Key}").ToList();
            return missing.Count == 0
                ? new ArpaTestResult(true, "Conexao OK. Views necessarias presentes.", views)
                : new ArpaTestResult(true, $"Conexao OK, mas faltam views: {string.Join(", ", missing)}. Use \"Preparar views\".", views);
        }
        catch (Exception ex)
        {
            return new ArpaTestResult(false, Describe(ex), new Dictionary<string, bool>());
        }
    }

    /// <summary>
    /// Usuario dedicado as views <c>sync_export</c>, usado pela atualizacao automatica
    /// (<see cref="AtualizarViewsAsync"/>): dono do schema <c>sync_export</c> e de tudo que
    /// esta nele, com SELECT nas tabelas do schema <c>public</c> do Arpa (o dono da view
    /// precisa ler as tabelas que ela le, e a introspeccao do script so enxerga colunas de
    /// tabelas legiveis). Sem INSERT/UPDATE/DELETE em nada, sem superuser, sem criar role
    /// nem banco. Ver docs/arpa-readonly-security-policy.md (excecao de 2026-12-04).
    /// </summary>
    public const string ViewsAutoRole = "ararasuite_sync_ddl";

    /// <summary>
    /// Um "Preparar views" por vez no processo (manual, do dashboard, ou automatico, do
    /// coletor): o script recria as views e da GRANT; duas execucoes simultaneas disputam
    /// os mesmos objetos.
    /// </summary>
    public static readonly SemaphoreSlim PrepareViewsLock = new(1, 1);

    /// <summary>
    /// Roda o script unico de views (introspectivo) e, se <paramref name="runtimeUser"/>
    /// for um identificador valido, concede leitura das views a ele - uma passada
    /// = views + permissao. Requer credencial DBA transitoria.
    /// Com <paramref name="habilitarAtualizacaoAutomatica"/>, cria/atualiza o usuario
    /// <see cref="ViewsAutoRole"/> (senha nova, gerada aqui), passa a ele o schema
    /// <c>sync_export</c> e roda o script ja como esse usuario - o que prova, na hora, que a
    /// atualizacao automatica vai funcionar. A senha volta em <see cref="ArpaDdlResult.AutoSenha"/>
    /// para o chamador gravar na conexao (DPAPI); nunca e logada.
    /// </summary>
    public async Task<ArpaDdlResult> PrepareViewsAsync(
        string host, int port, string database, string dbaUser, string dbaPassword,
        string? runtimeUser,
        CancellationToken cancellationToken,
        bool habilitarAtualizacaoAutomatica = false)
    {
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(BuildConnectionString(host, port, database, dbaUser, dbaPassword));
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            var versaoAnterior = await GetInstalledViewsVersionAsync(dataSource, cancellationToken);

            if (!habilitarAtualizacaoAutomatica)
            {
                return await AplicarScriptAsync(conn, runtimeUser, versaoAnterior, null, cancellationToken);
            }

            var senha = GerarSenha();
            await ConfigurarUsuarioViewsAsync(conn, database, senha, cancellationToken);
            await using var autoSource = NpgsqlDataSource.Create(BuildConnectionString(host, port, database, ViewsAutoRole, senha));
            await using var autoConn = await autoSource.OpenConnectionAsync(cancellationToken);
            return await AplicarScriptAsync(autoConn, runtimeUser, versaoAnterior, senha, cancellationToken);
        }
        catch (Exception ex)
        {
            return new ArpaDdlResult(false, Describe(ex));
        }
    }

    /// <summary>
    /// Atualizacao automatica: roda o script de views com o usuario
    /// <see cref="ViewsAutoRole"/> gravado na conexao, sem credencial DBA.
    /// </summary>
    public async Task<ArpaDdlResult> AtualizarViewsAsync(
        string host, int port, string database, string autoUser, string autoPassword,
        string? runtimeUser,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(BuildConnectionString(host, port, database, autoUser, autoPassword));
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            var versaoAnterior = await GetInstalledViewsVersionAsync(dataSource, cancellationToken);
            return await AplicarScriptAsync(conn, runtimeUser, versaoAnterior, null, cancellationToken);
        }
        catch (Exception ex)
        {
            return new ArpaDdlResult(false, Describe(ex));
        }
    }

    private static async Task<ArpaDdlResult> AplicarScriptAsync(
        NpgsqlConnection conn, string? runtimeUser, string? versaoAnterior, string? autoSenha,
        CancellationToken cancellationToken)
    {
        await using (var cmd = new NpgsqlCommand(LoadViewsScript(), conn) { CommandTimeout = 120 })
        {
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        // GRANT para o usuario runtime da conexao (o script nao o conhece).
        var grantedTo = string.Empty;
        if (!string.IsNullOrWhiteSpace(runtimeUser) && RoleNameRegex().IsMatch(runtimeUser))
        {
            var grants = $"""
                GRANT USAGE ON SCHEMA sync_export TO {runtimeUser};
                GRANT SELECT ON ALL TABLES IN SCHEMA sync_export TO {runtimeUser};
                ALTER DEFAULT PRIVILEGES IN SCHEMA sync_export GRANT SELECT ON TABLES TO {runtimeUser};
                """;
            await using var grantCmd = new NpgsqlCommand(grants, conn);
            await grantCmd.ExecuteNonQueryAsync(cancellationToken);
            grantedTo = $" Leitura concedida a '{runtimeUser}'.";
        }

        var created = await ListExistingViewsAsync(conn, cancellationToken);
        var createdList = created.Count > 0 ? string.Join(", ", created) : "(nenhuma)";
        var missing = AllViewNames.Where(v => !created.Contains(v)).ToList();
        var missingNote = missing.Count == 0 ? string.Empty
            : $" Nao criadas: {string.Join(", ", missing)} (schema do Arpa nao tem as tabelas — deixe esses toggles desmarcados).";
        var autoNote = autoSenha is null ? string.Empty
            : $" Atualizacao automatica ligada (usuario {ViewsAutoRole}): as proximas versoes das views sao aplicadas pelo agente.";

        return new ArpaDdlResult(
            created.Contains("produtos") && created.Contains("clientes"),
            $"Views sync_export: {createdList}.{grantedTo}{missingNote}{autoNote} Rode \"Testar conexao\".")
        {
            VersaoAnterior = versaoAnterior,
            AutoUsuario = autoSenha is null ? null : ViewsAutoRole,
            AutoSenha = autoSenha,
        };
    }

    /// <summary>
    /// Cria (ou atualiza a senha de) <see cref="ViewsAutoRole"/> e passa a ele o schema
    /// <c>sync_export</c> com as views e funcoes ja existentes - <c>CREATE OR REPLACE</c> so
    /// funciona para o dono do objeto. Roda como DBA, uma vez.
    /// </summary>
    private static async Task ConfigurarUsuarioViewsAsync(
        NpgsqlConnection dbaConn, string database, string senha, CancellationToken cancellationToken)
    {
        var role = ViewsAutoRole;
        var pwdLiteral = "'" + senha.Replace("'", "''") + "'";
        var dbIdent = "\"" + database.Replace("\"", "\"\"") + "\"";
        var sql = $"""
            DO $ddl$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{role}') THEN
                    CREATE ROLE {role} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION;
                END IF;
            END $ddl$;
            ALTER ROLE {role} WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD {pwdLiteral};
            GRANT CONNECT ON DATABASE {dbIdent} TO {role};
            GRANT USAGE ON SCHEMA public TO {role};
            GRANT SELECT ON ALL TABLES IN SCHEMA public TO {role};
            ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT ON TABLES TO {role};
            CREATE SCHEMA IF NOT EXISTS sync_export;
            ALTER SCHEMA sync_export OWNER TO {role};
            DO $own$
            DECLARE r record;
            BEGIN
                FOR r IN
                    SELECT c.relname, c.relkind
                    FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = 'sync_export' AND c.relkind IN ('v', 'm', 'r')
                LOOP
                    EXECUTE format('ALTER %s sync_export.%I OWNER TO {role}',
                        CASE r.relkind WHEN 'v' THEN 'VIEW' WHEN 'm' THEN 'MATERIALIZED VIEW' ELSE 'TABLE' END,
                        r.relname);
                END LOOP;
                FOR r IN
                    SELECT p.oid::regprocedure AS assinatura
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = 'sync_export'
                LOOP
                    EXECUTE format('ALTER FUNCTION %s OWNER TO {role}', r.assinatura);
                END LOOP;
            END $own$;
            """;
        await using var cmd = new NpgsqlCommand(sql, dbaConn) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string GerarSenha()
    {
        const string alfabeto = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        return System.Security.Cryptography.RandomNumberGenerator.GetString(alfabeto, 40);
    }

    /// <summary>
    /// Tipos que precisam de "Sincronizar tudo" ao passar de <paramref name="instalada"/> para
    /// <paramref name="embutida"/>: o script marca cada versao que mudou o conteudo de dados ja
    /// enviados (<c>-- ararasuite:sync_export_reenvio=VERSAO:tipo,tipo</c>); o coletor so le
    /// adiante da sua posicao, entao o que mudou para tras so chega por um reenvio completo.
    /// Instalada desconhecida (views antigas, sem marca de versao) = todas as marcas.
    /// </summary>
    public static IReadOnlyList<string> TiposParaReenviar(string? script, string? instalada, string? embutida)
    {
        if (string.IsNullOrWhiteSpace(script) || !Version.TryParse(embutida, out var ate))
        {
            return [];
        }

        Version.TryParse(instalada, out var desde);
        var tipos = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Match m in ReenvioRegex().Matches(script))
        {
            if (!Version.TryParse(m.Groups[1].Value, out var versao) || versao > ate || (desde is not null && versao <= desde))
            {
                continue;
            }

            foreach (var tipo in m.Groups[2].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                tipos.Add(tipo);
            }
        }

        return tipos.ToList();
    }

    /// <summary>Tipos a reenviar ao sair de <paramref name="instalada"/> para a versao embutida.</summary>
    public static IReadOnlyList<string> TiposParaReenviar(string? instalada)
        => TiposParaReenviar(LoadViewsScript(), instalada, EmbeddedViewsVersion);

    private static async Task<HashSet<string>> ListExistingViewsAsync(NpgsqlConnection conn, CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.views WHERE table_schema = 'sync_export'", conn);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    public async Task<ArpaDdlResult> CreateReadonlyUserAsync(
        string host, int port, string database, string dbaUser, string dbaPassword,
        string roleName, string rolePassword,
        CancellationToken cancellationToken)
    {
        if (!RoleNameRegex().IsMatch(roleName))
        {
            return new ArpaDdlResult(false, "Nome de usuario invalido. Use letras, numeros e _ (comecando por letra ou _).");
        }

        if (string.IsNullOrEmpty(rolePassword))
        {
            return new ArpaDdlResult(false, "Informe a senha do novo usuario read-only.");
        }

        var pwdLiteral = "'" + rolePassword.Replace("'", "''") + "'";
        var dbIdent = "\"" + database.Replace("\"", "\"\"") + "\"";

        try
        {
            await using var dataSource = NpgsqlDataSource.Create(BuildConnectionString(host, port, database, dbaUser, dbaPassword));
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);

            try
            {
                await using var create = new NpgsqlCommand(
                    $"CREATE ROLE {roleName} LOGIN PASSWORD {pwdLiteral} NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION",
                    conn);
                await create.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (PostgresException ex) when (ex.SqlState == "42710")
            {
                await using var alter = new NpgsqlCommand(
                    $"ALTER ROLE {roleName} WITH LOGIN PASSWORD {pwdLiteral}",
                    conn);
                await alter.ExecuteNonQueryAsync(cancellationToken);
            }

            var grants = $"""
                CREATE SCHEMA IF NOT EXISTS sync_export;
                GRANT CONNECT ON DATABASE {dbIdent} TO {roleName};
                GRANT USAGE ON SCHEMA sync_export TO {roleName};
                GRANT SELECT ON ALL TABLES IN SCHEMA sync_export TO {roleName};
                ALTER DEFAULT PRIVILEGES IN SCHEMA sync_export GRANT SELECT ON TABLES TO {roleName};
                REVOKE CREATE ON SCHEMA sync_export FROM {roleName};
                REVOKE CREATE ON SCHEMA public FROM {roleName};
                """;
            await using var grantCmd = new NpgsqlCommand(grants, conn);
            await grantCmd.ExecuteNonQueryAsync(cancellationToken);

            return new ArpaDdlResult(true, $"Usuario '{roleName}' criado/atualizado com acesso read-only a sync_export.");
        }
        catch (Exception ex)
        {
            return new ArpaDdlResult(false, Describe(ex));
        }
    }

    private static string BuildConnectionString(string host, int port, string database, string username, string password)
    {
        // Senha vazia e valida (Arpa com trust/peer). Mas username vazio faz o
        // Npgsql cair para o usuario do Windows do processo (o servico roda como
        // LocalSystem => "MAQUINA$"), gerando um erro confuso - isso sim e barrado.
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new InvalidOperationException("Usuario nao informado para a conexao com o Postgres do Arpa.");
        }

        return new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = port <= 0 ? 5432 : port,
            Database = database,
            Username = username,
            Password = password ?? string.Empty,
            Timeout = 10,
            CommandTimeout = 30,
        }.ConnectionString;
    }

    private static string Describe(Exception ex) => ex switch
    {
        // Auth integrada do Windows: senha vazia + o Postgres do Arpa pediu
        // SSPI/GSS no pg_hba -> o Npgsql conectou como a conta da maquina do
        // servico (LocalSystem => "MAQUINA$"), que nao e um role no Postgres.
        PostgresException { SqlState: "28000" } pg when pg.MessageText.Contains('$')
            => "O Postgres do Arpa pediu autenticacao integrada do Windows e rejeitou o servico (que roda como LocalSystem). "
               + "Defina uma senha para esse usuario no Postgres do Arpa, ou ajuste o pg_hba.conf desse acesso para 'trust' ou 'scram-sha-256'.",
        _ => PostgresErrorText.Describe(ex),
    };

    [GeneratedRegex("^[a-zA-Z_][a-zA-Z0-9_]{0,62}$")]
    private static partial Regex RoleNameRegex();

    [GeneratedRegex(@"ararasuite:sync_export_versao=([0-9][0-9.]*[0-9])")]
    private static partial Regex ViewsVersionRegex();

    [GeneratedRegex(@"ararasuite:sync_export_reenvio=([0-9][0-9.]*[0-9]):([a-z_]+(?:\s*,\s*[a-z_]+)*)")]
    private static partial Regex ReenvioRegex();
}

public sealed record ArpaTestResult(bool Ok, string Message, IReadOnlyDictionary<string, bool> Views);

public sealed record ArpaDdlResult(bool Ok, string Message)
{
    /// <summary>Versao das views gravada no Arpa antes deste "Preparar views" (null = sem marca).</summary>
    public string? VersaoAnterior { get; init; }

    /// <summary>Usuario da atualizacao automatica criado agora (null = nao habilitada).</summary>
    public string? AutoUsuario { get; init; }

    /// <summary>Senha gerada para <see cref="AutoUsuario"/> - gravar na conexao (DPAPI), nunca logar.</summary>
    public string? AutoSenha { get; init; }

    // O ToString gerado do record listaria a senha: um log do resultado a vazaria.
    public override string ToString() => $"ArpaDdlResult {{ Ok = {Ok}, Message = {Message} }}";
}
