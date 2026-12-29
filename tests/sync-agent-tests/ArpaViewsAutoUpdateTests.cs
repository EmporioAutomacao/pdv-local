using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SyncAgent.Collectors;
using SyncAgent.Provisioning;

namespace SyncAgent.Tests;

/// <summary>
/// Atualizacao automatica das views sync_export (SyncAgent 1.6.64): o "Preparar views"
/// cria o usuario ararasuite_sync_ddl (dono so do schema sync_export, le as tabelas do Arpa,
/// nao grava em nenhuma) e, nas versoes seguintes, o agente recria as views com ele, sem
/// credencial DBA, e agenda o "Sincronizar tudo" que a versao pedir.
/// </summary>
public sealed class ArpaViewsAutoUpdateTests
{
    private const string Script = """
        -- ararasuite:sync_export_reenvio=2026.11.28.1:venda,compra,financeiro
        -- ararasuite:sync_export_reenvio=2026.12.03.1:venda, financeiro
        -- ararasuite:sync_export_reenvio=2027.01.10.1:produto
        COMMENT ON SCHEMA sync_export IS 'ararasuite:sync_export_versao=2026.12.03.1';
        """;

    [Fact]
    public void Reenvio_so_das_versoes_entre_a_instalada_e_a_embutida()
    {
        Assert.Equal(["financeiro", "venda"], ArpaDdlRunner.TiposParaReenviar(Script, "2026.11.28.1", "2026.12.03.1"));
        Assert.Equal(["compra", "financeiro", "venda"], ArpaDdlRunner.TiposParaReenviar(Script, "2026.11.25.1", "2026.12.03.1"));
        // views antigas sem marca de versao: todas as marcas ate a embutida
        Assert.Equal(["compra", "financeiro", "venda"], ArpaDdlRunner.TiposParaReenviar(Script, null, "2026.12.03.1"));
        // ja na versao embutida: nada
        Assert.Empty(ArpaDdlRunner.TiposParaReenviar(Script, "2026.12.03.1", "2026.12.03.1"));
    }

    [Fact]
    public void Script_embutido_marca_o_reenvio_da_versao_atual()
    {
        Assert.Equal(["compra", "financeiro", "venda"], ArpaDdlRunner.TiposParaReenviar("2026.11.25.1"));
        Assert.Equal(["venda"], ArpaDdlRunner.TiposParaReenviar("2026.12.03.1"));
    }

    [Fact]
    public void Mesma_versao_que_falhou_espera_o_intervalo()
    {
        var updater = new ArpaViewsAutoUpdater(NullLogger<ArpaViewsAutoUpdater>.Instance, null!, null!, null!);
        var agora = DateTimeOffset.UtcNow;
        Assert.True(updater.DeveTentar("c1", "2026.12.03.1", agora));

        updater.RegistrarTentativa("c1", "2026.12.03.1", agora);

        Assert.False(updater.DeveTentar("c1", "2026.12.03.1", agora.AddMinutes(10)));
        Assert.True(updater.DeveTentar("c1", "2026.12.03.1", agora + ArpaViewsAutoUpdater.IntervaloEntreTentativas));
        Assert.True(updater.DeveTentar("c1", "2027.01.10.1", agora.AddMinutes(10))); // versao nova tenta ja
        Assert.True(updater.DeveTentar("c2", "2026.12.03.1", agora.AddMinutes(10)));
    }

    [Fact]
    public async Task Preparar_views_liga_a_atualizacao_e_o_usuario_das_views_nao_grava_nos_dados()
    {
        var connectionString = Environment.GetEnvironmentVariable("SYNCAGENT_TEST_PG");
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        var admin = new NpgsqlConnectionStringBuilder(connectionString);
        var db = "arpa_auto_" + Guid.NewGuid().ToString("N")[..12];
        var leitura = "ro_" + Guid.NewGuid().ToString("N")[..10];
        await ExecAsync(connectionString, $"CREATE DATABASE {db}");
        await ExecAsync(connectionString, $"CREATE ROLE {leitura} LOGIN PASSWORD 'leitura-teste'");
        try
        {
            var dbCs = new NpgsqlConnectionStringBuilder(connectionString) { Database = db, Pooling = false }.ConnectionString;
            await ExecAsync(dbCs, $"""
                CREATE TABLE produtos(codigo integer, descricao varchar);
                CREATE TABLE clientes(codigo integer, nome varchar, cnpj_cpf varchar);
                INSERT INTO produtos VALUES (1, 'Racao');
                INSERT INTO clientes VALUES (1, 'Cliente', '23214849000163');
                GRANT CONNECT ON DATABASE {db} TO {leitura};
                """);

            var runner = new ArpaDdlRunner(NullLogger<ArpaDdlRunner>.Instance);
            var host = admin.Host!;
            var port = admin.Port;

            // Views antigas, criadas pelo DBA (como hoje em producao), numa versao anterior.
            var antigo = await runner.PrepareViewsAsync(host, port, db, admin.Username!, admin.Password ?? "", leitura, CancellationToken.None);
            Assert.True(antigo.Ok, antigo.Message);
            Assert.Null(antigo.AutoSenha);
            await ExecAsync(dbCs, "COMMENT ON SCHEMA sync_export IS 'ararasuite:sync_export_versao=2026.11.28.1'");

            // "Preparar views" com a atualizacao automatica ligada.
            var ligado = await runner.PrepareViewsAsync(host, port, db, admin.Username!, admin.Password ?? "", leitura,
                CancellationToken.None, habilitarAtualizacaoAutomatica: true);
            Assert.True(ligado.Ok, ligado.Message);
            Assert.Equal(ArpaDdlRunner.ViewsAutoRole, ligado.AutoUsuario);
            Assert.False(string.IsNullOrWhiteSpace(ligado.AutoSenha));
            Assert.Equal("2026.11.28.1", ligado.VersaoAnterior);
            Assert.DoesNotContain(ligado.AutoSenha!, ligado.ToString());
            Assert.Equal(ArpaDdlRunner.ViewsAutoRole, await ScalarAsync(dbCs, "SELECT nspowner::regrole::text FROM pg_namespace WHERE nspname = 'sync_export'"));
            Assert.Equal(0L, await ScalarAsync(dbCs, $"SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'sync_export' AND c.relkind = 'v' AND c.relowner::regrole::text <> '{ArpaDdlRunner.ViewsAutoRole}'"));

            // Proxima versao: o agente recria as views so com o usuario das views.
            await ExecAsync(dbCs, "COMMENT ON SCHEMA sync_export IS 'ararasuite:sync_export_versao=2026.11.28.1'");
            var automatico = await runner.AtualizarViewsAsync(host, port, db, ArpaDdlRunner.ViewsAutoRole, ligado.AutoSenha!, leitura, CancellationToken.None);
            Assert.True(automatico.Ok, automatico.Message);
            Assert.Equal("2026.11.28.1", automatico.VersaoAnterior);
            Assert.Equal($"ararasuite:sync_export_versao={ArpaDdlRunner.EmbeddedViewsVersion}",
                await ScalarAsync(dbCs, "SELECT obj_description('sync_export'::regnamespace)"));

            // O usuario das views nao grava nos dados do Arpa.
            var autoCs = new NpgsqlConnectionStringBuilder(dbCs) { Username = ArpaDdlRunner.ViewsAutoRole, Password = ligado.AutoSenha }.ConnectionString;
            foreach (var escrita in new[]
            {
                "INSERT INTO produtos VALUES (2, 'X')",
                "UPDATE produtos SET descricao = 'Y'",
                "DELETE FROM clientes",
                "TRUNCATE produtos",
                "DROP TABLE produtos",
                "ALTER TABLE produtos ADD COLUMN z int",
            })
            {
                var erro = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(autoCs, escrita));
                Assert.Contains(erro.SqlState, new[] { "42501" }); // insufficient_privilege / must be owner
            }

            // O usuario de leitura continua lendo as views recriadas.
            var leituraCs = new NpgsqlConnectionStringBuilder(dbCs) { Username = leitura, Password = "leitura-teste" }.ConnectionString;
            Assert.Equal(1L, await ScalarAsync(leituraCs, "SELECT count(*) FROM sync_export.produtos"));
        }
        finally
        {
            // Os usuarios sao do cluster inteiro: o banco precisa sair primeiro (com as
            // conexoes dos usuarios de teste derrubadas), senao o DROP ROLE falha e o
            // usuario fica para o proximo teste.
            NpgsqlConnection.ClearAllPools();
            await ExecAsync(connectionString, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{db}' AND pid <> pg_backend_pid()");
            await ExecAsync(connectionString, $"DROP DATABASE IF EXISTS {db}");
            await ExecAsync(connectionString, $"DROP ROLE IF EXISTS {leitura}");
            await ExecAsync(connectionString, $"DROP ROLE IF EXISTS {ArpaDdlRunner.ViewsAutoRole}");
        }
    }

    private static async Task ExecAsync(string cs, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(string cs, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return await cmd.ExecuteScalarAsync();
    }
}
