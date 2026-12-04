using System.Text.Json.Serialization;

namespace SyncAgent.Configuration;

/// <summary>
/// Conexao Arpa Control gerida localmente pelo dashboard do agente
/// (aba Configuracoes > Arpa). Substitui o ArpaControlConexao do ERP para esta
/// instalacao. Cada conexao aponta para um banco Arpa Control e e mapeada a uma
/// Loja/Estoque do ERP (<see cref="LojaCodigo"/>).
///
/// A lista e persistida cifrada por DPAPI LocalMachine em
/// <c>ArpaCollector:LocalConnectionsProtectedFile</c> (contem senhas).
/// </summary>
public sealed record ArpaLocalConnection
{
    public string Id { get; init; } = string.Empty;

    public string Nome { get; init; } = string.Empty;

    public string Host { get; init; } = string.Empty;

    public int Port { get; init; } = 5432;

    public string Database { get; init; } = string.Empty;

    public string Username { get; init; } = string.Empty;

    public string Password { get; init; } = string.Empty;

    /// <summary>
    /// Nome da Loja/Estoque no ERP. Vai como <c>loja_codigo</c> no payload dos
    /// eventos de estoque desta conexao (o ERP resolve/cria a Loja por nome em
    /// <c>domain_processor.resolve_estoque_for_venda</c>).
    /// </summary>
    public string LojaCodigo { get; init; } = string.Empty;

    /// <summary>
    /// CNPJ da Empresa dona da Loja acima, obtido de <see cref="Provisioning.ArpaLoja.EmpresaCnpj"/>
    /// quando o operador escolhe a Loja no dropdown (nunca digitado a mao). Vai
    /// como <c>empresa_cnpj</c> no payload dos eventos de estoque/venda/compra -
    /// sem ele, <c>sync_api.domain_processor.resolve_empresa_for_venda</c> no ERP
    /// nao consegue resolver a Empresa a partir do payload e cai no fallback de
    /// "empresa unica ativa", que pode deixar a Loja/Estoque sem empresa
    /// vinculada quando esse fallback roda depois da resolucao de estoque.
    /// Vazio so em conexoes antigas, de quando o estoque ainda podia ser digitado
    /// a mao (hoje sempre vem de um estoque existente, ver <see cref="Provisioning.ArpaLojaRule"/>).
    /// </summary>
    public string EmpresaCnpj { get; init; } = string.Empty;

    /// <summary>
    /// Razao social da Empresa dona da Loja acima (mesma origem de <see cref="EmpresaCnpj"/>).
    /// Vai como <c>empresa_nome</c> no payload junto com <see cref="EmpresaCnpj"/>.
    /// </summary>
    public string EmpresaNome { get; init; } = string.Empty;

    /// <summary>
    /// Nome da tabela de preco do ERP que recebe custo/preco dos produtos desta
    /// conexao (vai como <c>tabela_preco</c> no heartbeat, contrato Sync 2.17.0).
    /// Vazio = o ERP usa a sua unica tabela; com mais de uma no ERP e obrigatorio
    /// e a conexao nao coleta ate ser informado (<see cref="Provisioning.ArpaTabelaPrecoRule"/>).
    /// </summary>
    public string TabelaPreco { get; init; } = string.Empty;

    public bool ControlaEstoque { get; init; }

    public bool SyncProdutos { get; init; } = true;

    public bool SyncClientes { get; init; } = true;

    public bool SyncEstoque { get; init; }

    public bool SyncVendas { get; init; }

    /// <summary>
    /// Financeiro (parcelas/titulos). Forcado a true sempre que
    /// <see cref="SyncVendas"/> estiver habilitado - ver
    /// <c>ArpaStandardEntities.Build</c> - porque o ERP so cria
    /// TituloReceber/TituloPagar a partir do evento <c>entity_type=financeiro</c>,
    /// nunca a partir do evento de venda. Esse campo por si so so importa
    /// quando se quer financeiro sem trazer vendas.
    /// </summary>
    public bool SyncFinanceiro { get; init; }

    /// <summary>
    /// Contas bancarias de cobranca (<c>entity_type=cobranca</c>, contrato Sync
    /// 2.10.0). View <c>sync_export.cobranca</c> best-effort — pulada se o schema
    /// de contas bancarias do Arpa nao bater com o template.
    /// </summary>
    public bool SyncCobranca { get; init; }

    /// <summary>
    /// Catalogo de planos de historico financeiro (<c>entity_type=plano_historico</c>,
    /// contrato Sync 2.11.0). View <c>sync_export.plano_historico</c> best-effort.
    /// </summary>
    public bool SyncPlanoHistorico { get; init; }

    /// <summary>
    /// Compras (<c>entity_type=compra</c>). View <c>sync_export.compras</c>
    /// best-effort. Diferente do par Vendas-&gt;Financeiro, NAO e forcado por
    /// <see cref="SyncFinanceiro"/> nem forca-o: a correlacao entre
    /// TituloPagar e Compra e feita nos dois sentidos pelo ERP
    /// (<c>sync_api.domain_processor.resolve_compra_for_financeiro</c> e
    /// <c>vincular_titulos_pagar_soltos</c>), sem depender de ordem de chegada
    /// nem de acoplamento de toggles no agente. Desligado por padrao (opt-in),
    /// igual a <see cref="SyncCobranca"/>/<see cref="SyncPlanoHistorico"/>.
    /// </summary>
    public bool SyncCompra { get; init; }

    /// <summary>
    /// Ordens de Servico de assistencia tecnica (<c>entity_type=ordem_servico</c>,
    /// contrato Sync 2.23.0). View <c>sync_export.ordens_servico</c> (tabelas
    /// <c>servicos</c>/<c>objetos_servicos</c>/<c>os_servicos</c>). Desligado por padrao
    /// (opt-in) e so coletado quando o ERP declara aceitar o tipo
    /// (<c>accepted_entity_types</c>). As vendas geradas pela OS continuam vindo por
    /// <see cref="SyncVendas"/>.
    /// </summary>
    public bool SyncOrdemServico { get; init; }

    public int BatchSize { get; init; } = 5000;

    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Usuario dedicado as views (<see cref="Provisioning.ArpaDdlRunner.ViewsAutoRole"/>), criado
    /// pelo "Preparar views" com a opcao "atualizar as views sozinho". Com ele o agente
    /// recria as views <c>sync_export</c> quando a versao embutida for mais nova, sem pedir
    /// a credencial DBA de novo. Dono so do schema <c>sync_export</c>, com SELECT nas
    /// tabelas do Arpa e sem escrita em dado nenhum. Vazio = atualizacao automatica
    /// desligada. Nunca vai para o navegador (so o booleano "ligada").
    /// </summary>
    public string ViewsAutoUsername { get; init; } = string.Empty;

    /// <summary>Senha gerada para <see cref="ViewsAutoUsername"/> (fica neste arquivo DPAPI).</summary>
    public string ViewsAutoPassword { get; init; } = string.Empty;

    [JsonIgnore]
    public bool ViewsAutoLigada => !string.IsNullOrWhiteSpace(ViewsAutoUsername);
}
