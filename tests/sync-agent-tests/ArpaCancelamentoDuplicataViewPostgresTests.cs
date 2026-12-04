using System.Text.Json;
using Npgsql;
using SyncAgent.Provisioning;

namespace SyncAgent.Tests;

/// <summary>
/// Views 2026.12.03.1 (contrato Sync 2.25.0): parcela e titulo a pagar cancelados
/// saem CANCELADO; o financeiro traz o numero da parcela e a duplicata/boleto de
/// parcelas_duplicata; a venda cancelada deixa de ser excluida. O cancelamento e o
/// boleto gerados depois entram no occurred_at. Caso real (Brasilia): a venda 9343 foi
/// cancelada e os 12 titulos chegavam ao ERP como ABERTO. Tabelas no formato real de
/// Anapolis/Brasilia (conferido em 2026-12-03).
/// </summary>
public sealed class ArpaCancelamentoDuplicataViewPostgresTests
{
    private const string Setup = """
        CREATE TABLE clientes(codigo integer, nome varchar, cnpj_cpf varchar);
        CREATE TABLE cabecalho_ordem_servico(ordem integer, dataordem date, cliente integer, status varchar,
            hora_abertura time, data_fechamento date, hora_fechamento time,
            data_cancelamento date, hora_cancelamento time, compl_cancelamento varchar);
        CREATE TABLE parcelas(ordem integer, parcela integer, valor numeric, vencimento date, codigo integer,
            usuario integer, data date, hora time, antecipado boolean, enviar_remessa boolean);
        CREATE TABLE parcelas_quitadas(parcela integer, usuario integer, valor_pago numeric, data_pgto date,
            data date, hora time, codigo_id integer);
        CREATE TABLE parcelas_canceladas(parcela integer, usuario integer, motivo integer, complemento varchar,
            data date, hora time, codigo_id integer);
        CREATE TABLE parcelas_duplicata(parcela integer, duplicata varchar, portador integer, data date, hora time,
            usuario integer, convenio integer, enviado_banco boolean, vencimento_gerado date, aceite boolean,
            datamovimentacao timestamp, documento varchar, mensagem text, codigo_barras varchar,
            linha_digitavel varchar, boleto_externo integer);
        CREATE TABLE apagar(codigo integer, vencimento date, valor numeric, tipo_documento varchar, documento varchar,
            data_emissao date, data_lancamento date, hora_lancamento time, historico integer, fornecedor integer);
        CREATE TABLE apagar_canceladas(parcela integer, usuario integer, motivo integer, complemento varchar,
            data date, hora time);
        CREATE TABLE apagar_quitadas(parcela integer, usuario integer, valor_pago numeric, data_pgto date, data date, hora time);

        INSERT INTO clientes VALUES (1875, 'FERNANDES MERCADO PETSHOP', '23.214.849/0001-63');
        -- venda 9343 fechada ha 10 dias e cancelada ontem 16:02; venda 9344 normal
        INSERT INTO cabecalho_ordem_servico VALUES (9343, current_date - 10, 1875, 'C', '15:55',
            current_date - 10, '15:56', current_date - 1, '16:02', 'CANCELAMENTO DA VENDA NUMERO: 9343');
        INSERT INTO cabecalho_ordem_servico VALUES (9344, current_date - 4, 1875, 'F', '10:00',
            current_date - 4, '10:30', NULL, NULL, NULL);

        -- parcela 12 da venda cancelada (titulo 23518), cancelada ontem 16:02
        INSERT INTO parcelas VALUES (9343, 12, 102.80, current_date + 20, 23518, 39, current_date - 10, '15:56', false, false);
        INSERT INTO parcelas_canceladas VALUES (23518, 39, 1, 'CANCELAMENTO DA VENDA NUMERO: 9343', current_date - 1, '16:02', 1417);
        -- parcela 2 da venda 9344 com boleto gerado ha 2 dias 09:00
        INSERT INTO parcelas VALUES (9344, 2, 213.49, current_date + 30, 23118, 39, current_date - 4, '10:30', false, false);
        INSERT INTO parcelas_duplicata VALUES (23118, '29912400009305002', 1, current_date - 2, '09:00', 39, 1, true,
            current_date + 30, false, NULL, '', NULL, '00191000000000000', '00190.00009 01234.567890', 77);
        -- parcela sem boleto
        INSERT INTO parcelas VALUES (9344, 3, 213.49, current_date + 60, 23119, 39, current_date - 4, '10:30', false, false);

        -- titulo a pagar lancado ha 5 dias e cancelado ontem 11:00; outro em aberto
        INSERT INTO apagar VALUES (600, current_date + 10, 50, 'NF', 'A', current_date - 6, current_date - 5, '08:00', 1, 10);
        INSERT INTO apagar_canceladas VALUES (600, 1, 1, 'NOTA DEVOLVIDA', current_date - 1, '11:00');
        INSERT INTO apagar VALUES (601, current_date + 10, 60, 'NF', 'B', current_date - 6, current_date - 5, '08:00', 1, 10);
        """;

    [Fact]
    public async Task Cancelamento_numero_da_parcela_e_boleto_saem_nas_views()
    {
        var connectionString = Environment.GetEnvironmentVariable("SYNCAGENT_TEST_PG");
        if (string.IsNullOrWhiteSpace(connectionString)) return;
        var db = "arpa_cancelamento_" + Guid.NewGuid().ToString("N")[..12];
        await using (var admin = new NpgsqlConnection(connectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {db}", admin);
            await create.ExecuteNonQueryAsync();
        }
        try
        {
            var cs = new NpgsqlConnectionStringBuilder(connectionString) { Database = db, Pooling = false };
            await using var conn = new NpgsqlConnection(cs.ConnectionString);
            await conn.OpenAsync();
            await using (var setup = new NpgsqlCommand(Setup, conn)) await setup.ExecuteNonQueryAsync();
            using var stream = typeof(ArpaDdlRunner).Assembly.GetManifestResourceStream("SyncAgent.Arpa.sync-export-views.sql")!;
            using var reader = new StreamReader(stream);
            await using (var script = new NpgsqlCommand(await reader.ReadToEndAsync(), conn)) await script.ExecuteNonQueryAsync();

            // parcela cancelada: CANCELADO, motivo e occurred no cancelamento (depois da parcela)
            var cancelada = await Payload(conn, "sync_export.financeiro", "23518");
            Assert.Equal("CANCELADO", cancelada.GetProperty("status").GetString());
            Assert.Equal("CANCELAMENTO DA VENDA NUMERO: 9343", cancelada.GetProperty("motivo_cancelamento").GetString());
            Assert.Equal("12", cancelada.GetProperty("parcela_numero").GetString());
            Assert.Equal(JsonValueKind.Null, cancelada.GetProperty("numero_duplicata").ValueKind);
            Assert.True(await Igual(conn, "sync_export.financeiro", "23518", 1, "16:02"), "cancelamento posterior adianta o occurred_at");

            // parcela com boleto: numero da parcela, duplicata e boleto; occurred na geracao do boleto
            var boleto = await Payload(conn, "sync_export.financeiro", "23118");
            Assert.Equal("ABERTO", boleto.GetProperty("status").GetString());
            Assert.Equal("2", boleto.GetProperty("parcela_numero").GetString());
            Assert.Equal("29912400009305002", boleto.GetProperty("numero_duplicata").GetString());
            Assert.Equal("00190.00009 01234.567890", boleto.GetProperty("linha_digitavel").GetString());
            Assert.Equal("00191000000000000", boleto.GetProperty("codigo_barras").GetString());
            Assert.True(boleto.GetProperty("enviado_banco").GetBoolean());
            Assert.Equal("77", boleto.GetProperty("codigo_boleto_externo").GetString());
            Assert.True(await Igual(conn, "sync_export.financeiro", "23118", 2, "09:00"), "boleto gerado depois adianta o occurred_at");

            // sem boleto: as chaves vao com null (o ERP limpa o boleto apagado no Arpa)
            var semBoleto = await Payload(conn, "sync_export.financeiro", "23119");
            Assert.Equal(JsonValueKind.Null, semBoleto.GetProperty("numero_duplicata").ValueKind);
            Assert.Equal(JsonValueKind.Null, semBoleto.GetProperty("linha_digitavel").ValueKind);
            Assert.True(await Igual(conn, "sync_export.financeiro", "23119", 4, "10:30"), "sem cancelamento nem boleto, occurred igual ao de antes");

            // a pagar cancelado / em aberto
            var pagarCancelado = await Payload(conn, "sync_export.financeiro", "pag-600");
            Assert.Equal("CANCELADO", pagarCancelado.GetProperty("status").GetString());
            Assert.Equal("NOTA DEVOLVIDA", pagarCancelado.GetProperty("motivo_cancelamento").GetString());
            Assert.True(await Igual(conn, "sync_export.financeiro", "pag-600", 1, "11:00"), "cancelamento do pagar adianta o occurred_at");
            Assert.Equal("ABERTO", (await Payload(conn, "sync_export.financeiro", "pag-601")).GetProperty("status").GetString());

            // venda cancelada aparece (antes era excluida) com data_cancelamento
            var vendaCancelada = await Payload(conn, "sync_export.vendas", "9343");
            Assert.Equal("C", vendaCancelada.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.String, vendaCancelada.GetProperty("data_cancelamento").ValueKind);
            Assert.True(await Igual(conn, "sync_export.vendas", "9343", 1, "16:02"), "cancelamento da venda adianta o occurred_at");
            var vendaNormal = await Payload(conn, "sync_export.vendas", "9344");
            Assert.Equal(JsonValueKind.Null, vendaNormal.GetProperty("data_cancelamento").ValueKind);
            Assert.True(await Igual(conn, "sync_export.vendas", "9344", 4, "10:30"), "venda nao cancelada mantem o occurred_at do fechamento");

            await using var contagem = new NpgsqlCommand(
                "SELECT (SELECT count(*) FROM sync_export.financeiro) * 100 + (SELECT count(DISTINCT entity_key) FROM sync_export.financeiro)", conn);
            Assert.Equal(505L, (long)(await contagem.ExecuteScalarAsync())!);

            await using var futuro = new NpgsqlCommand(
                "SELECT (SELECT count(*) FROM sync_export.financeiro WHERE occurred_at_utc > now()) + (SELECT count(*) FROM sync_export.vendas WHERE occurred_at_utc > now())", conn);
            Assert.Equal(0L, (long)(await futuro.ExecuteScalarAsync())!);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(connectionString);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {db}", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task<JsonElement> Payload(NpgsqlConnection conn, string view, string key)
    {
        await using var cmd = new NpgsqlCommand($"SELECT payload_json FROM {view} WHERE entity_key = @k", conn);
        cmd.Parameters.AddWithValue("k", key);
        var json = (string?)await cmd.ExecuteScalarAsync() ?? throw new InvalidOperationException($"{view} sem a linha {key}");
        return JsonDocument.Parse(json).RootElement;
    }

    private static async Task<bool> Igual(NpgsqlConnection conn, string view, string key, int diasAtras, string hora)
    {
        await using var cmd = new NpgsqlCommand(
            $"SELECT occurred_at_utc = ((current_date - @d) + @h::time) AT TIME ZONE 'Etc/GMT+3' FROM {view} WHERE entity_key = @k", conn);
        cmd.Parameters.AddWithValue("d", diasAtras);
        cmd.Parameters.AddWithValue("h", hora);
        cmd.Parameters.AddWithValue("k", key);
        return await cmd.ExecuteScalarAsync() is true;
    }
}
