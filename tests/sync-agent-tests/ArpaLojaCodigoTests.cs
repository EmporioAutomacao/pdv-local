using System.Text.Json.Nodes;
using SyncAgent.Collectors;

namespace SyncAgent.Tests;

public sealed class ArpaLojaCodigoTests
{
    [Theory]
    [InlineData("estoque")]
    [InlineData("venda")]
    [InlineData("compra")]
    [InlineData("ordem_servico")]
    [InlineData("catalogo")]
    [InlineData("financeiro")]
    public void Injeta_loja_nos_eventos_por_loja_e_nos_que_resolvem_a_conexao(string entityType)
    {
        var payload = new JsonObject { ["titulo_externo_id"] = "23518" };

        ArpaLojaCodigo.Injetar(entityType, "BSB", payload);

        Assert.Equal("BSB", payload["loja_codigo"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("produto")]
    [InlineData("cliente")]
    [InlineData("plano_historico")]
    public void Nao_injeta_em_cadastro_global(string entityType)
    {
        var payload = new JsonObject();

        ArpaLojaCodigo.Injetar(entityType, "BSB", payload);

        Assert.Null(payload["loja_codigo"]);
    }

    [Fact]
    public void Nao_sobrescreve_a_loja_da_view_nem_injeta_vazio()
    {
        var daView = new JsonObject { ["loja_codigo"] = "DA-VIEW" };
        ArpaLojaCodigo.Injetar("financeiro", "BSB", daView);
        Assert.Equal("DA-VIEW", daView["loja_codigo"]!.GetValue<string>());

        var semLoja = new JsonObject();
        ArpaLojaCodigo.Injetar("financeiro", " ", semLoja);
        Assert.Null(semLoja["loja_codigo"]);
    }
}
