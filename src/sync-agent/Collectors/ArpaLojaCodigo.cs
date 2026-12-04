using System.Text.Json.Nodes;

namespace SyncAgent.Collectors;

/// <summary>
/// Injeta o <c>loja_codigo</c> da conexao (nome da Loja/Estoque no ERP) no payload
/// dos eventos que dependem da Loja, quando a view <c>sync_export</c> nao o traz.
/// Usado pela coleta normal (<see cref="ArpaCollector"/>) e pelo re-sync sob demanda
/// (<see cref="ArpaResyncProcessor"/>), para as duas listas nao divergirem.
/// <list type="bullet">
/// <item>estoque, venda, compra e ordem_servico sao chaveados por Loja no ERP;</item>
/// <item>catalogo e financeiro usam a loja para achar a Conexao Arpa certa quando o
/// agente tem mais de uma conexao. Codigos de titulo se repetem entre bases Arpa
/// (Anapolis e Brasilia tem 2.200 em comum), e sem a loja o ERP rejeita o evento
/// financeiro de um agente com varias conexoes (contrato 2.25.0).</item>
/// </list>
/// </summary>
public static class ArpaLojaCodigo
{
    public static readonly IReadOnlySet<string> EntityTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "estoque", "venda", "compra", "ordem_servico", "catalogo", "financeiro",
    };

    public static void Injetar(string entityType, string? lojaCodigo, JsonObject payload)
    {
        if (EntityTypes.Contains(entityType)
            && !string.IsNullOrWhiteSpace(lojaCodigo)
            && payload["loja_codigo"] is null)
        {
            payload["loja_codigo"] = lojaCodigo;
        }
    }
}
