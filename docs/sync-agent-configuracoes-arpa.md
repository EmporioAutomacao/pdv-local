# Configuracoes > Arpa - Referencia da tela

Data: 05/09/2026

Referencia da aba **Configuracoes > Arpa** do dashboard local do Sync Agent
(`http://127.0.0.1:47891/config/arpa`). E onde o suporte/instalador liga o
coletor Arpa e cadastra as conexoes com o(s) banco(s) Arpa Control do
cliente, sem editar arquivo nem mexer no ERP.

Como a sincronizacao funciona de ponta a ponta (ciclo, marcadores, `event_id`,
envio ao ERP, "Sincronizar tudo", dead-letter):
[sync-agent-sincronizacao.md](sync-agent-sincronizacao.md).

Vale a partir de **1.6.2** (a tela existe desde 1.4.0; o botao de
ligar/desligar, o dropdown de Loja e a trava anti-duplicata sao de 1.6.2).

## O que a tela faz

```
Configuracoes > Arpa
├── Coletor Arpa: [Ativado|Desativado]   <- botao Ativar/Desativar coletor
├── Envio ao ERP                          <- tamanho do lote de envio (1.6.36+)
├── Sincronizar agora                     <- checkboxes de entidade + botao (1.6.36+)
├── Conexoes (tabela)                     <- uma linha por banco Arpa Control
│     Editar | Sincronizar | Sincronizar tudo (+ checkboxes de entidade) | Remover
└── Adicionar / Editar conexao (form)
      Nome, Loja/Estoque (dropdown do ERP),
      Host/Porta/Database, Usuario/Senha (read-only), Batch size,
      toggles: Produtos / Clientes / Estoque / Vendas / Financeiro / Compras /
      Cobranca / Plano de historicos,
      "Controla o estoque desta Loja", "Ativa"
      [Salvar] [Testar conexao] [Limpar]
      > Preparar banco Arpa (requer credencial DBA)
          [Preparar views sync_export] [Criar usuario read-only]
```

Todas as telas do dashboard local (incluindo esta) ganharam um botao de
**modo escuro** na barra de navegacao a partir de 1.6.36 — preferencia
lembrada no navegador (`localStorage`), sem afetar nenhum outro usuario nem
o proprio agente.

## 1. Ligar/desligar o coletor (botao)

O botao **Ativar coletor** / **Desativar coletor** no topo da pagina liga e
desliga toda a coleta Arpa **na hora** - sem editar `appsettings.json`, sem
reiniciar o servico `AraraSuiteSync`.

- Enquanto desativado, **nenhuma conexao coleta** (o heartbeat, o envio de
  vendas do PDV e o dispatcher continuam normais).
- Desativar pede confirmacao.
- A preferencia fica em `arpa-collector-settings.json` (JSON simples, **sem
  segredo**: `{"enabled": true|false}`), no mesmo diretorio de secrets do
  agente (ao lado de `provisioning.dpapi`). Caminho derivado de
  `Provisioning:ProtectedFile`.

**Precedencia:** o valor do botao manda sobre `ArpaCollector:Enabled` do
`appsettings.json`. Enquanto o botao **nunca foi usado** naquela instalacao,
vale o `appsettings.json` (padrao `false`) - instalacoes antigas nao mudam de
comportamento so por atualizar. Uma vez usado o botao, o `appsettings.json`
deixa de importar para esse liga/desliga.

| Estado do arquivo | `appsettings.json` | Coletor |
|---|---|---|
| arquivo nao existe | `Enabled=false` | desligado (padrao) |
| arquivo nao existe | `Enabled=true` | ligado |
| `{"enabled": true}` | qualquer | **ligado** |
| `{"enabled": false}` | qualquer | **desligado** |

Cliente que **nao usa Arpa Control**: deixar desativado (botao, ou
`Enabled=false` se o botao nunca foi usado).

## 2. Envio ao ERP (1.6.36+)

Painel logo abaixo do liga/desliga do coletor. Controla `ErpDispatcher:BatchSize`
— quantos eventos **ja coletados** vao em cada `POST /v1/sync/events:batch`
para o ERP. **Nao confundir com o Batch size de cada conexao** (secao 3): esse
outro e sobre **leitura** das views Arpa, este aqui e sobre **envio**.

- Padrao **1000** (antes era 50 fixo no instalador, sem como editar sem mexer
  em `appsettings.json`).
- Campo numerico (1-5000) + botao **Salvar**. Efeito imediato no proximo
  ciclo de despacho, sem reiniciar o servico.
- Preferencia fica em `erp-dispatcher-settings.json` (JSON simples, sem
  segredo: `{"batchSize": N}`), mesmo diretorio dos outros arquivos de
  preferencia local (secao "Arquivos nesta maquina"). Enquanto o campo nunca
  foi usado, vale o `ErpDispatcher:BatchSize` do `appsettings.json`.

Endpoint: `POST /config/arpa/erp-batch-size` (`batch_size`, validado 1-5000
tanto no navegador quanto no servidor).

## 3. Sincronizar agora — o que sincronizar (1.6.36+)

Painel com uma checkbox por tipo de entidade (Clientes, Produtos, Estoque,
Vendas, Financeiro, Compras, Cobranca, Plano-hist) + "Selecionar/Desmarcar
tudo". Controla o que o botao **Sincronizar** (por linha, na tabela de
conexoes — ver secao 4) processa da proxima vez que for clicado.

- Todas marcadas por padrao — se ninguem mexer, o comportamento e identico
  ao de antes desta selecao existir (processa tudo que estiver com o toggle
  ligado em cada conexao).
- **E uma selecao de uma vez so, nao muda nada permanente.** Desmarcar
  "Produtos" aqui e clicar Sincronizar so pula Produtos **nesse ciclo** — o
  toggle "Produtos" de cada conexao continua ligado, e o proximo ciclo
  automatico (ou um novo clique com tudo marcado) volta a processar produtos
  normalmente. Nao zera nem mexe em nenhum watermark — as entidades fora da
  selecao simplesmente nao sao lidas naquele ciclo.

## 4. Conexoes

Cada linha da tabela e uma conexao com um banco Arpa Control, mapeada a uma
Loja/Estoque do ERP. Salvas **nesta maquina**, cifradas por DPAPI LocalMachine
em `arpa-connections.dpapi` (contem senha). Precedencia sobre
`ConnectionString`/`Entities` estaticos do `appsettings.json`.

Campos do formulario:

| Campo | Observacao |
|---|---|
| **Nome** | Rotulo livre da conexao (ex.: "Loja Centro"). Ao escolher a Loja no dropdown, e pre-preenchido com o nome dela se estiver vazio. |
| **Loja/Estoque (nome no ERP)** | Dropdown - ver secao 5. |
| **Host / Porta / Database** | Conexao Postgres do Arpa Control. |
| **Usuario / Senha** | Deve ser um usuario **read-only** (ver secao 6). Ao **editar** uma conexao a Senha vem em branco (nunca vai para o navegador) e assim fica: *Salvar* e *Testar conexao* usam a senha ja guardada. So digite para trocar. |
| **Batch size** | Linhas por lote na leitura das views (default 5000). |
| **Produtos / Clientes / Estoque / Vendas / Financeiro** | O que essa conexao sincroniza. O agente monta a query padrao contra `sync_export.<view>`. |
| **Compras** | Compras/notas de entrada (`entity_type=compra`) → `compras.Compra` + `CompraItem` no ERP, ja recebidas (sem passar pelo fluxo manual de confirmacao/recebimento). Vinculo com `financeiro.TituloPagar` ja sincronizado (`compra_externa_id`) e feito automaticamente pelo ERP nos dois sentidos, sem depender de ordem de chegada — nao precisa ligar Financeiro para Compras funcionar, nem o contrario. View `sync_export.compras` **best-effort** (sem schema padrao fixo conhecido — so o fallback dinamico; sem tabela de itens identificavel, a compra ainda e criada com itens vazios). |
| **Cobranca** | Contas bancarias de cobranca (`entity_type=cobranca`, contrato Sync 2.10.0) → `cobranca.ContaCobranca` no ERP. View `sync_export.cobranca` **best-effort** (o schema de contas bancarias do Arpa varia muito) — se nao bater, aparece "pulada" no log e o toggle nao coleta nada. |
| **Plano de historicos** | Catalogo de planos de historico financeiro (`entity_type=plano_historico`, contrato Sync 2.11.0) → `financeiro.PlanoHistoricoFinanceiro`. View `sync_export.plano_historico` **best-effort**. |
| **Controla o estoque desta Loja** | Quando marcado, eventos `estoque` desta conexao gravam o saldo na Loja; senao so cadastro. |
| **Ativa** | Desmarcar pausa so essa conexao, sem apagar. |

Botoes por linha: **Editar**, **Sincronizar**, **Sincronizar tudo**, **Remover**.

**Sincronizar** (1.6.6+) dispara um ciclo agora e abre um painel de **log ao
vivo** logo abaixo da tabela, mostrando linha a linha o que esta acontecendo:
por entidade (`Produtos: N lido(s), M novo(s)/alterado(s)`, idem
Clientes/Estoque/Vendas/Financeiro — a partir de 1.6.36, entidades fora da
selecao do painel "Sincronizar agora" (secao 3) aparecem como `pulado (fora
da selecao desta sincronizacao manual)`), o envio ao ERP (`aceitos`, `rejeitados`,
`falhas`), os snapshots que vem do ERP (operadores/produtos/pagamentos/clientes
do PDV) e o resultado final. Se ja houver uma sincronizacao em andamento, o
painel espera ela comecar. O botao **Fechar** aparece ao concluir.
Endpoint: `GET /config/arpa/sync-log` (JSON: `run_id`, `running`, `lines`).

Acima do log ficam as **etapas** do ciclo (Leitura Arpa -> Envio ao ERP ->
[Re-sync sob demanda] -> Snapshots do ERP -> Conclusao) e uma **barra de
progresso** (1.6.14+ so apos o ciclo; a partir de **1.6.52** tambem durante
ele), alimentada por `pending_outbox_events`/`dead_letter_events` de
`GET /status`:

| Momento | Barra | Texto |
|---|---|---|
| Leitura Arpa | Animada (total ainda desconhecido) | `Lendo do Arpa... N evento(s) na fila de envio ao ERP.` |
| Envio ao ERP em diante | Percentual: base = maior pendente visto no ciclo | `Enviando ao ERP: X de Y evento(s) confirmado(s) (P%).` |
| Ciclo concluido, ainda ha pendentes | Continua do mesmo percentual (nao volta a 0%) e segue sondando `/status` a cada 5s por ate ~15 min | `N evento(s) ainda pendente(s)... proximos ciclos automaticos.` |
| Tudo confirmado | 100% (fica visivel se acompanhou o ciclo) | `Todos os eventos foram confirmados pelo ERP.` |

Barra laranja = ha eventos em dead-letter (ver `docs/sync-agent-runbook-incidentes.md`).
Como o dispatcher manda um lote por ciclo (tamanho em "Envio ao ERP", secao 2),
um ciclo "concluido" com milhares de eventos ainda pendentes e normal - a barra
mostra a fila drenando nos ciclos seguintes. Recarregar a pagina no meio de um
ciclo restaura log, etapas e barra.

**Sincronizar tudo** (1.6.9+) relê do Arpa um periodo e reenvia ao ERP o
cadastro e o movimento da conexao (produtos, clientes, estoque, vendas,
financeiro, compras, cobranca, plano_historico - as entidades ligadas nessa
conexao). Use para backfill ou para corrigir dados errados no ERP. Pede
confirmacao (pode gerar milhares de eventos; drenam ao tamanho de lote
configurado em "Envio ao ERP", secao 2).

A partir de 1.6.36, um grupo de checkboxes de entidade (por linha, ao lado do
botao) restringe **quais entidades** sao reenviadas — as demais nao sao
tocadas. Todas marcadas por padrao.

Um seletor ao lado do botao escolhe o **periodo** do reenvio (1.6.25+; data
final a partir de 1.6.59):

| Opcao | Periodo |
|---|---|
| **Tudo** | Todo o historico, ate o momento do clique. |
| **Ultimos 3 meses** / **Ontem e hoje** | Da meia-noite local de 3 meses atras / de ontem ate agora. Antes de 1.6.59 era uma janela movel (`agora - 3 meses` / `agora - 1 dia`), e a opcao se chamava "Ultimo dia": como as datas do Arpa caem na meia-noite local, ela perdia as vendas de ontem. |
| **Data especifica** | Campos **de** e **ate** (`input type="date"`, ate hoje). Da meia-noite da data inicial ate o fim do dia da data final, no fuso da maquina do agente (a coluna `date` do Arpa cai na meia-noite local). Data final = hoje vai ate o momento do clique. |

**Como funciona (1.6.59+).** O clique grava um *job* de reenvio da conexao em
`sync_agent.agent_state` (`collector.arpa.<conexao>.resync_job`): periodo,
entidades, geracao e um cursor por entidade. A cada ciclo, depois da coleta
incremental, o coletor le o periodo de cada entidade a partir do cursor do job
(ate 10 paginas por ciclo; o resto continua no ciclo seguinte, inclusive apos
reiniciar o servico). O **watermark da coleta incremental nao e alterado** —
antes de 1.6.59 o botao zerava ou movia o watermark, e a coleta normal relia
tudo dali ate agora. A geracao de resync e incrementada a cada job, para os
`event_id` do reenvio sairem novos e o ERP reaplicar em vez de deduplicar.

A coleta incremental usa uma geracao **fixa**
(`collector.arpa.<conexao>.incremental_generation`, gravada na primeira coleta
da 1.6.59 com a geracao que ela ja usava, para a atualizacao nao mudar nenhum
`event_id`). Antes de 1.6.59 ela usava a geracao de resync, e cada
"Sincronizar tudo" fazia a releitura dos ultimos 2 dias reenviar ao ERP, com IDs
novos, **todas** as entidades, inclusive as nao marcadas. Na VM isso aparecia
como 47 rejeicoes a cada clique: os vendedores do catalogo (1.6.58) recusados
por um ERP anterior a 0.0.169.

**Trava (1.6.59+).** Enquanto o job existir, a conexao **nao aceita outro
Sincronizar tudo**: o servidor responde HTTP 409 com o periodo e a fase, e o
botao fica desabilitado como "Reenvio em andamento...", com o status abaixo
(a tela consulta a cada 5s). O job termina, e a trava libera, quando:

1. a leitura de todas as entidades do periodo terminou; e
2. nao ha mais evento do Arpa dessas entidades `pending`/`in_flight` capturado
   desde o inicio do reenvio (a coleta incremental das mesmas entidades entra na
   conta e drena junto). **Dead-letter nao segura a trava.**

Um tipo que falha na leitura (ex.: view best-effort ausente nesse Arpa) e tentado
de novo a cada ciclo. O reenvio so desiste dele depois de **3 falhas seguidas
durante pelo menos 30 minutos**, para que uma queda curta de rede nao o faca
desistir. Ao terminar com falhas, o log do ciclo mostra "concluido COM FALHAS" e
a linha da conexao continua mostrando o que nao foi reenviado e o motivo
(`collector.arpa.<conexao>.resync_last`) ate o proximo reenvio concluido.

O pedido e recusado com o coletor Arpa desativado ou com a conexao inativa, porque
nesses casos o reenvio nunca avancaria. Um reenvio ja em andamento que nao avanca
mostra o motivo no status: conexao pausada, inativa ou coletor desativado.

A trava e por conexao: um reenvio na loja ANP nao impede outro na loja BSB.
**Cancelar reenvio** apaga o job: o que ja foi lido continua na fila e segue para
o ERP; o resto do periodo nao e lido. Remover a conexao tambem apaga o job.

Endpoints:

- `POST /config/arpa/full-resync`: `id`, `since_preset=all|3m|1d|custom`,
  `since_date` e `until_date` (`yyyy-MM-dd`) quando `custom`, `entity_types`.
  Responde 409 `{ok:false, running:true, message}` se ja houver reenvio.
- `POST /config/arpa/cancel-resync`: `id`.
- `GET /config/arpa/resync-status`: `jobs[]` com `id`, `phase` (`reading` ou
  `sending`), `phase_text`, `period`, `entity_types`, `pending`, `started_at`.

Botoes do formulario: **Salvar**, **Testar conexao** (valida credencial +
presenca das views `sync_export`), **Limpar**.

## 5. Empresa, Loja/Estoque e Tabela de preco - dropdowns do ERP

A partir da **1.6.50** o formulario segue a ordem **Empresa -> Estoque ->
Tabela de preco**, tudo vindo do ERP (`GET .../lojas`):

| Campo | Lista | Selecao automatica |
| --- | --- | --- |
| Empresa | Empresas donas de algum estoque no ERP | Se o ERP tem uma so empresa |
| Loja/Estoque | Estoques da empresa escolhida (os em uso por outro SyncAgent aparecem desabilitados) | Se a empresa tem um so estoque livre |
| Tabela de preco | Tabelas da empresa escolhida; se ela nao tem nenhuma, as sem empresa no ERP; se nem isso, todas | Se sobra uma so tabela |

Trocar a empresa limpa estoque e tabela e refaz a selecao automatica. Conexao
antiga sem empresa salva abre com a empresa do estoque dela. A empresa gravada
na conexao (`empresa_cnpj`/`empresa_nome` dos eventos) e sempre a dona do
estoque no ERP, mesmo que o POST venha direto da API. As tabelas de preco so
trazem a razao social da empresa, entao o filtro delas compara o nome.

### Loja/Estoque (1.6.2+)

O campo *Loja/Estoque (nome no ERP)* e um **dropdown** com as Lojas/Estoque
realmente cadastradas no ERP do cliente, buscadas em
`GET /v1/sync/agents/{instanceId}/lojas` (contrato `../sync` 2.7.0). Antes era
texto livre e um typo criava uma Loja nova sem querer no ERP.

- O valor escolhido (o **nome** da Loja) vai como `loja_codigo` nos eventos de
  estoque/venda; o ERP resolve a Loja por esse nome
  (`sync_api.domain_processor`).
- **O estoque sempre e um ja existente no ERP** (1.6.49+). A opcao "Outro
  (digitar manualmente)" foi removida: salvar exige escolher um estoque da
  lista, e o agente recusa com **HTTP 400** um nome que o ERP nao tem. Um nome
  digitado que nao batia com o cadastro deixava a conexao sem estoque/empresa
  no ERP, e estoque e preco vindos do Arpa eram descartados.
- Com o ERP **fora do ar**, so da para salvar mantendo o estoque que a conexao
  ja tinha (para editar os outros campos); trocar de estoque espera o ERP
  voltar. Um estoque salvo que sumiu do ERP aparece como "nao encontrada no
  ERP - escolha outra".
- **Uma Loja/Estoque so pode estar em UMA conexao.** Salvar uma conexao
  apontando para uma Loja que ja esta em outra e recusado com **HTTP 409**:
  `A Loja/Estoque 'X' ja esta vinculada a conexao 'Y'`. Comparacao por nome,
  sem diferenciar maiusculas. Motivo: se duas conexoes escrevem estoque/venda
  na mesma Loja, o ERP nao sabe qual e a fonte. Um aviso ja aparece no
  formulario antes de salvar.

## 5.1 Tabela de preco (1.6.49+, contrato `../sync` 2.17.0)

O campo *Tabela de preco (ERP)* define em qual tabela de preco do ERP caem o
custo e o preco de venda dos produtos desta conexao. A lista vem do mesmo
`GET .../lojas` (`tabelas_preco[]`) e o nome escolhido vai no heartbeat como
`tabela_preco`.

| Tabelas no ERP | Campo | Comportamento |
| --- | --- | --- |
| Nenhuma | "Automatica" | Produtos sincronizam; preco/custo nao sao gravados (log no ERP). |
| Uma (a "Geral" de todo tenant novo) | "Automatica (Geral)" | Usada automaticamente, nada a escolher. |
| Mais de uma | **Obrigatorio** | Sem escolher, salvar e recusado e a conexao fica **pausada**. |

Conexao pausada (mais de uma tabela e nenhuma escolhida, ou a escolhida foi
apagada no ERP):

- o coletor **nao le nada** desta conexao (nem clientes/estoque/vendas) e o
  re-sync pedido pelo ERP falha com o mesmo motivo; o watermark nao anda, entao
  apos a correcao a conexao retoma de onde parou, sem perder dados;
- o motivo aparece no topo do dashboard e desta tela (botao **Escolher agora**),
  em `config_warnings`/`arpa_blocked_connections` de `/status` e na coluna
  "Tabela de preco" como **Informar!**;
- a bandeja mostra o item **Acao necessaria** e repete o aviso a cada 30 min
  enquanto a pendencia existir.

Conexao sem o toggle *Produtos* nunca e pausada por isso (nao ha preco a
gravar). Com o ERP fora do ar, o agente usa a ultima lista obtida (cache de
5 min); se nunca obteve a lista, nao pausa - o ERP rejeita os produtos com
preco do lado dele, com o mesmo motivo.

## 6. Preparar banco Arpa (requer credencial DBA)

Bloco recolhivel para o primeiro setup de uma conexao. Pede uma credencial de
**administrador do Postgres do Arpa**, usada **so naquele comando** e **nunca
gravada**. A **Senha DBA pode ficar em branco** se esse Postgres usa
`trust`/`peer` (comum em Arpa local - sem senha para o `postgres`); so o
**Usuario DBA** e obrigatorio. Se o servidor exigir autenticacao integrada do
Windows, o teste falha com mensagem explicando (o servico roda como LocalSystem
e nao consegue usar essa auth).

- **Preparar views sync_export** (1.6.9+): roda `infra/arpa/sync-export-views.sql`
  — um **script unico e generico** que **introspecta o schema real** do Arpa
  (nomes de tabela/coluna variam entre versoes) e cria `sync_export.produtos`
  (com preco), `.clientes` e `.estoque`. `occurred_at_utc` vem, em ordem: da
  tabela de log de alteracao (`alterados`/`alterados_clientes`/
  `produtos_altera_quantidade` -> sincronizacao **incremental** de verdade),
  senao de uma coluna temporal na propria tabela, senao timestamp fixo (carga
  inicial). `vendas`/`financeiro` so sao criadas se as tabelas padrao existirem
  (nao existem no Arpa Sistemas legado -> deixe esses toggles desmarcados).
  `sync_export.financeiro` cobre **contas a receber e a pagar** (o payload leva
  `natureza` = `receber` | `pagar`; o ERP grava `TituloReceber`/`TituloPagar`).
  O ramo de `contas_pagar` so entra se a tabela existir e, se o schema divergir
  do template, e pulado sem derrubar o de `contas_receber`.
  A **mesma passada** ja concede leitura das views ao Usuario da conexao. A
  mensagem lista o que foi criado e o que foi pulado. Nao precisa mais editar
  SQL por cliente.
- **Criar usuario read-only**: cria um role so-leitura com `GRANT SELECT` nas
  views, para usar em Usuario/Senha da conexao.

### 6.0 Atualizacao automatica das views (SyncAgent 1.6.64)

No bloco "Preparar banco Arpa", a opcao **"Deixar o agente atualizar as views sozinho
nas proximas versoes"** vem marcada. Com ela, o "Preparar views":

1. cria (ou troca a senha de) o usuario `ararasuite_sync_ddl`: dono so do schema
   `sync_export` e das views/funcoes dele, com `SELECT` nas tabelas do Arpa e sem escrita
   em nenhuma (ver `docs/arpa-readonly-security-policy.md`, excecao de 2026-12-04);
2. roda o script de views **ja com esse usuario**, o que prova na hora que a atualizacao
   automatica vai funcionar;
3. grava usuario e senha (gerada, 40 caracteres) na conexao, cifrados por DPAPI. O navegador
   so recebe "ligada/desligada".

Precisa da conexao **salva** e apontando para o mesmo servidor/porta/banco; senao o
"Preparar views" funciona mas avisa que a atualizacao automatica nao foi ligada. Salvar a
conexao preserva a credencial; trocar servidor ou banco a descarta. Para desligar, rode
"Preparar views" com a opcao desmarcada.

Depois disso, quando o agente for atualizado para uma versao com views novas, o coletor
(`Collectors/ArpaViewsAutoUpdater.cs`) recria as views sozinho no primeiro ciclo, sem pausa.
Se falhar (Arpa fora do ar, permissao removida), a conexao fica pausada com o aviso
"Preparar views" de sempre, o motivo vai para o log do ciclo e o agente tenta de novo a cada
30 minutos.

**Reenvio agendado.** Algumas versoes mudam o conteudo de linhas ja enviadas (ex.:
2026.12.03.1 passou a mandar a parcela cancelada como `CANCELADO`), e o coletor so le
adiante da sua posicao. O script marca, por versao, os tipos que precisam de "Sincronizar
tudo" (`-- ararasuite:sync_export_reenvio=VERSAO:tipo,tipo`). Ao recriar as views, manual ou
automaticamente, o agente agenda esse reenvio (todo o historico, so esses tipos) e o inicia
assim que a conexao nao tiver outro "Sincronizar tudo" em andamento. Quem mudar o script e
precisar de reenvio: acrescente a marca junto com a nova versao.

### 6.1 Versao das views e pausa automatica (contrato `../sync` 2.19.0)

O bloco fica destacado (borda e fundo ambar, "⚠" no titulo) nos temas claro e
escuro. Antes o titulo quase sumia no tema escuro.

O script grava a propria versao no banco do Arpa (ultima instrucao:
`COMMENT ON SCHEMA sync_export IS 'ararasuite:sync_export_versao=AAAA.MM.DD.N'`).
A cada ciclo, antes de coletar cada conexao, o agente compara essa marca com a
versao do script que ele traz:

| Situacao | O que acontece |
|---|---|
| Views sem marca (antigas ou criadas a mao) ou de versao menor, ERP 0.0.164+ | **Coleta da conexao pausada**. Retoma de onde parou depois de "Preparar views" |
| Mesma situacao, ERP antigo | **So aviso** ("atualize o ERP e depois prepare as views"). A coleta continua no formato atual |
| Banco local sem um `entity_type` que a conexao coleta | **Pausada** ate a rotina "Corrigir outbox_events_entity_type_check" |

Onde aparece:
- aviso no topo de todas as paginas e em `/status` (`config_warnings`,
  `arpa_blocked_connections[].kinds`, `arpa_connection_warnings`);
- selo na linha da conexao: "⚠ Preparar views (pausada)" ou "⚠ Corrigir banco
  local (pausada)";
- em **Editar**, o motivo aparece acima do bloco, e o bloco abre sozinho quando o
  motivo e "Preparar views";
- log do ciclo: "Conexao "X": PAUSADA - ...";
- **no ERP (agente 1.6.56+ e ERP 0.0.166+):** notificacao para os superusuarios
  quando o aviso aparece e quando e resolvido. Ver `docs/sync-agent-avisos-no-erp.md`.

**Link direto:** nos avisos (topo do dashboard, caixas desta pagina, inclusive a
do ERP antigo) o texto **"Preparar views"** e um link para
`/config/arpa?preparar=<id da conexao>#dbadetails`. Ao abrir, a pagina entra na
edicao da conexao, abre o bloco "Preparar banco Arpa", rola ate ele e poe o cursor
no Usuario DBA. Na bandeja, o item "Acao necessaria" e o **clique no balao** de
"sincronizacao pausada" abrem o mesmo endereco.

**Botao ocupado:** ao clicar em "Preparar views sync_export" (ou "Testar conexao" /
"Criar usuario read-only"), o botao fica inativo com um indicador girando
("Preparando views..."). Os outros botoes de acao tambem ficam travados ate a
resposta. O servidor recusa um segundo "Preparar views" simultaneo, por exemplo
vindo de outra aba, com "Ja existe um Preparar views em execucao".

Heartbeat, envio ao ERP do que ja esta na fila e PDV **nao** param. Depois de um
"Preparar views" bem-sucedido o agente comeca um ciclo novo na hora, e a pausa
sai.

Com o ERP antigo o botao "Preparar views" recusa e explica o motivo; ha uma opcao
explicita de forcar, nao recomendada. Ver
`docs/sync-agent-catalogo-vinculos-arpa.md`.

## Endpoints locais usados por esta tela

| Metodo | Rota local | Uso |
|---|---|---|
| GET | `/config/arpa` | HTML da tela |
| GET | `/config/arpa/lojas` | Lista de Lojas do ERP (proxy autenticado para `GET /v1/sync/agents/{id}/lojas`). `{ok:false}` quando offline/nao provisionado. |
| GET | `/config/arpa/sync-log` | Log ao vivo da ultima sincronizacao (`run_id`, `running`, `lines[]`). |
| POST | `/config/arpa/set-enabled` | `enabled=true|false` - grava `arpa-collector-settings.json` |
| POST | `/config/arpa/erp-batch-size` | `batch_size` (1-5000) - grava `erp-dispatcher-settings.json` (1.6.36+) |
| POST | `/config/arpa/save` | Cria/edita conexao. **409** se a Loja ja estiver em outra conexao. |
| POST | `/config/arpa/delete` | Remove conexao (`id`) |
| POST | `/config/arpa/sync-now` | Dispara um ciclo. `entity_types` opcional (lista separada por virgula, 1.6.36+) filtra so para esse ciclo, sem tocar watermark. |
| POST | `/config/arpa/full-resync` | Ajusta os watermarks da conexao (`id`, `since_preset=all\|3m\|1d\|custom` + `since_date`) + dispara ciclo — re-envia o periodo escolhido (1.6.9+; periodo a partir de 1.6.25). `entity_types` opcional (1.6.36+) restringe quais entidades tem o watermark tocado. |
| POST | `/config/arpa/test` | Testa conexao |
| POST | `/config/arpa/prepare-views` | Roda o script unico de views + GRANT ao Usuario (credencial DBA no corpo) |
| POST | `/config/arpa/create-user` | Cria role read-only (credencial DBA no corpo) |

## Arquivos nesta maquina

| Arquivo | Conteudo | Cifrado |
|---|---|---|
| `arpa-collector-settings.json` | `{"enabled": bool}` - liga/desliga do botao | nao (nao e segredo) |
| `erp-dispatcher-settings.json` | `{"batchSize": int}` - tamanho do lote de envio ao ERP (1.6.36+) | nao (nao e segredo) |
| `arpa-connections.dpapi` | lista de conexoes, **com senha** | DPAPI LocalMachine |

Todos no diretorio de `Provisioning:ProtectedFile` (padrao:
`<InstallRoot>\Sync\Secrets\`).

## Ver tambem

- `infra/arpa/sync-export-views.sql` - o script unico e generico das views.
- `docs/arpa-collector-piloto.md` - usuario read-only, preflight, troubleshooting
  de erros de coleta.
- `docs/arpa-readonly-security-policy.md` - politica de acesso read-only.
- `docs/sync-agent-runbook-incidentes.md` - triagem de falhas.
- `../sync/openapi/erp-api-v1.yaml` - contrato do endpoint `/lojas`
  (`AgentLojasResponse`, 2.7.0).
