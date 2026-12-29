using System.Text.Json;
using Npgsql;
using SyncAgent.Provisioning;
using Xunit;

namespace SyncAgent.Tests;

/// <summary>
/// Views 2026.12.28.3 (contrato Sync 2.27.0): a venda leva numero_nota, serie_nota e
/// data_emissao_nota. O ERP usa a nota para reconhecer a venda do Mercado Livre
/// faturada no Arpa. So roda com SYNCAGENT_TEST_PG; cada caso usa um banco proprio.
/// </summary>
public sealed class ArpaNotaVendaViewPostgresTests
{
    private static readonly string? ConnectionString = Environment.GetEnvironmentVariable("SYNCAGENT_TEST_PG");

    private const string Cabecalho =
        "CREATE TABLE cabecalho_ordem_servico(ordem int, dataordem date, hora_abertura time, data_fechamento date, hora_fechamento time, cliente int{0}); ";

    private static async Task<Dictionary<string, (DateTime Occurred, JsonElement Payload)>> LerAsync(string ddl)
    {
        var db = "views_" + Guid.NewGuid().ToString("N")[..12];
        await ExecAsync(ConnectionString!, $"CREATE DATABASE {db}");
        try
        {
            var cs = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = db, Pooling = false }.ConnectionString;
            using var stream = typeof(ArpaDdlRunner).Assembly.GetManifestResourceStream("SyncAgent.Arpa.sync-export-views.sql")!;
            using var script = new StreamReader(stream);
            await ExecAsync(cs, ddl);
            await ExecAsync(cs, await script.ReadToEndAsync());

            var result = new Dictionary<string, (DateTime, JsonElement)>();
            await using var conn = new NpgsqlConnection(cs);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT entity_key, occurred_at_utc, payload_json FROM sync_export.vendas", conn);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                // Add falha se a nota multiplicar a venda
                result.Add(reader.GetString(0), (reader.GetDateTime(1).ToUniversalTime(), JsonDocument.Parse(reader.GetString(2)).RootElement));
            }
            return result;
        }
        finally
        {
            await ExecAsync(ConnectionString!, $"DROP DATABASE IF EXISTS {db}");
        }
    }

    private static async Task ExecAsync(string cs, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    // fechamento em 25/11 14:32:10 de Brasilia
    private static readonly DateTime Fechamento = new(2026, 11, 25, 17, 32, 10, DateTimeKind.Utc);

    [Fact]
    public async Task Nota_vem_da_tabela_de_notas_e_a_emissao_posterior_atualiza_o_occurred_at()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString)) return;

        var vendas = await LerAsync(
            string.Format(Cabecalho, "") +
            "CREATE TABLE notas(ordem int, nota int, serie varchar(3), dataemissao date); " +
            "INSERT INTO cabecalho_ordem_servico SELECT g, '2026-11-25', '09:00', '2026-11-25', '14:32:10', NULL FROM generate_series(1, 6) g; " +
            "INSERT INTO notas VALUES (1, 4212, '28', '2026-11-25'), " +
            "(2, 4213, '28', '2026-11-28'), " +                                  // emitida tres dias depois
            "(3, 4214, '28', '2026-11-26'), (3, 4215, '28', '2026-11-27'), " +   // duas: vale a ultima
            "(4, 0, '28', '2026-11-30'), " +                                     // ainda sem numero
            "(6, 4216, ' ', '2999-01-01');");                                    // data errada, no futuro

        Assert.Equal(6, vendas.Count);
        Assert.Equal("4212", vendas["1"].Payload.GetProperty("numero_nota").GetString());
        Assert.Equal("28", vendas["1"].Payload.GetProperty("serie_nota").GetString());
        Assert.StartsWith("2026-11-25", vendas["1"].Payload.GetProperty("data_emissao_nota").GetString());
        Assert.Equal(Fechamento, vendas["1"].Occurred); // a emissao so com data nao recua o fechamento
        Assert.Equal(new DateTime(2026, 11, 28, 3, 0, 0, DateTimeKind.Utc), vendas["2"].Occurred);
        Assert.Equal("4215", vendas["3"].Payload.GetProperty("numero_nota").GetString());
        foreach (var semNota in new[] { "4", "5" })
        {
            Assert.Equal(JsonValueKind.Null, vendas[semNota].Payload.GetProperty("numero_nota").ValueKind);
            Assert.Equal(JsonValueKind.Null, vendas[semNota].Payload.GetProperty("data_emissao_nota").ValueKind);
            Assert.Equal(Fechamento, vendas[semNota].Occurred);
        }
        Assert.Equal(JsonValueKind.Null, vendas["6"].Payload.GetProperty("serie_nota").ValueKind);
        Assert.Equal(Fechamento, vendas["6"].Occurred); // data futura nunca vira occurred_at
    }

    [Fact]
    public async Task Coluna_de_nota_no_cabecalho_tem_prioridade_e_completa_com_a_tabela()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString)) return;

        var vendas = await LerAsync(
            string.Format(Cabecalho, ", numero_nota varchar(20)") +
            "CREATE TABLE notas(ordem int, nota int, serie varchar(3), dataemissao date); " +
            "INSERT INTO cabecalho_ordem_servico VALUES (1, '2026-11-25', '09:00', '2026-11-25', '14:32:10', NULL, '900'), " +
            "(2, '2026-11-25', '09:00', '2026-11-25', '14:32:10', NULL, ''); " +
            "INSERT INTO notas VALUES (1, 901, '28', '2026-11-25'), (2, 902, '28', '2026-11-25');");

        Assert.Equal("900", vendas["1"].Payload.GetProperty("numero_nota").GetString());
        Assert.Equal(JsonValueKind.Null, vendas["1"].Payload.GetProperty("serie_nota").ValueKind); // serie e de outra nota
        Assert.Equal("902", vendas["2"].Payload.GetProperty("numero_nota").GetString());
        Assert.Equal("28", vendas["2"].Payload.GetProperty("serie_nota").GetString());
    }

    [Fact]
    public async Task Nota_cancelada_nao_vale_e_a_de_venda_vem_antes_da_devolucao()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString)) return;

        // colunas e casos reais de Anapolis
        var vendas = await LerAsync(
            string.Format(Cabecalho, "") +
            "CREATE TABLE notas(nota int, ordem int, dataemissao date, cancelada varchar(1), controle_hora time, serie varchar(3), tipo varchar(2)); " +
            "INSERT INTO cabecalho_ordem_servico SELECT g, '2026-11-25', '09:00', '2026-11-25', '14:32:10', NULL FROM generate_series(1, 4) g; " +
            "INSERT INTO notas VALUES " +
            "(109, 1, '2026-11-25', 'S', '11:05', '8', 'V'), (88, 1, '2026-11-25', 'N', '11:03', '8', 'V'), " + // cancelada depois da valida
            "(203, 2, '2026-11-25', 'S', '12:17', '8', 'V'), " +                                               // so cancelada
            "(300, 3, '2026-11-25', 'N', '10:00', '1', 'V'), (301, 3, '2026-11-26', 'N', '10:00', '1', 'D'), " + // devolucao depois
            "(400, 4, '2026-11-25', NULL, '10:00', '1', 'V'), (99, 4, '2026-11-25', NULL, '10:05', '1', 'V');"); // mesma data: a hora decide

        Assert.Equal("88", vendas["1"].Payload.GetProperty("numero_nota").GetString());
        Assert.Equal(JsonValueKind.Null, vendas["2"].Payload.GetProperty("numero_nota").ValueKind);
        Assert.Equal("300", vendas["3"].Payload.GetProperty("numero_nota").GetString());
        Assert.Equal("99", vendas["4"].Payload.GetProperty("numero_nota").GetString());
    }

    [Fact]
    public async Task Sem_fonte_de_nota_as_chaves_nao_vao()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString)) return;

        var vendas = await LerAsync(
            string.Format(Cabecalho, "") +
            "INSERT INTO cabecalho_ordem_servico VALUES (1, '2026-11-25', '09:00', '2026-11-25', '14:32:10', NULL);");

        Assert.False(vendas["1"].Payload.TryGetProperty("numero_nota", out _));
        Assert.False(vendas["1"].Payload.TryGetProperty("data_emissao_nota", out _));
        Assert.Equal(Fechamento, vendas["1"].Occurred);
    }

    [Fact]
    public async Task Emissao_em_texto_nao_derruba_a_view()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString)) return;

        var vendas = await LerAsync(
            string.Format(Cabecalho, "") +
            "CREATE TABLE notas(ordem varchar(10), nota varchar(10), dataemissao varchar(12)); " +
            "INSERT INTO cabecalho_ordem_servico VALUES (1, '2026-11-25', '09:00', '2026-11-25', '14:32:10', NULL); " +
            "INSERT INTO notas VALUES ('1', ' 4212 ', '25/11/2026');");

        Assert.Equal("4212", vendas["1"].Payload.GetProperty("numero_nota").GetString());
        Assert.False(vendas["1"].Payload.TryGetProperty("data_emissao_nota", out _));
    }
}
