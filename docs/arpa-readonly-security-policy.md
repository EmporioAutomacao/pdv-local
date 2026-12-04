# Politica de Seguranca - Arpa Read-Only

Data: 31/05/2026

## Regra inegociavel

O SyncAgent **nunca grava dados no banco do Arpa**.

O fluxo permitido e somente:

```text
Arpa -> SyncAgent -> ERP
```

Nao existe fluxo permitido:

```text
ERP -> SyncAgent -> Arpa
SyncAgent -> Arpa
```

## Permissoes permitidas no Arpa

O usuario usado pelo SyncAgent no banco Arpa deve ter somente:

- `CONNECT` no banco;
- `USAGE` no schema de exportacao, quando aplicavel;
- `SELECT` nas views/tabelas estritamente necessarias para exportacao.

Permissoes proibidas:

- `INSERT`;
- `UPDATE`;
- `DELETE`;
- `TRUNCATE`;
- `CREATE`;
- `ALTER`;
- `DROP`;
- ownership de tabelas/schema;
- superuser;
- permissao administrativa.

## Views de exportacao

As views `sync_export.*` sao uma fronteira de leitura. Elas devem expor apenas
os dados necessarios para sincronizacao com o ERP.

Aplicar/criar views no Arpa e uma atividade de administracao do banco, fora do
runtime do SyncAgent. O usuario runtime do SyncAgent nao deve conseguir criar,
alterar ou remover views. A unica excecao e o usuario das views
(`ararasuite_sync_ddl`), descrita em "Excecao aprovada em 2026-12-04".

## Checklist obrigatorio

Antes de habilitar o collector:

1. Confirmar usuario read-only.
2. Confirmar que o usuario nao e dono de tabelas/views.
3. Confirmar que `INSERT`, `UPDATE`, `DELETE`, `CREATE`, `ALTER` e `DROP` foram negados.
4. Rodar preflight de permissao.
5. Rodar preflight das views.
6. Habilitar collector somente apos as validacoes.

## NO-GO

Nao habilitar o SyncAgent se:

- o usuario do Arpa tiver permissao de escrita;
- o usuario do Arpa for superuser;
- o usuario conseguir criar ou alterar objetos;
- o collector depender de tabela interna alem das views aprovadas;
- houver qualquer proposta de escrita no Arpa pelo SyncAgent.

## Bloqueio detectado no piloto Anapolis

Em 31/05/2026, a conexao Anapolis cadastrada no ERP foi diagnosticada usando
`postgres`, com superuser e permissoes de escrita. Essa credencial pode ser
usada apenas por DBA/admin para preparacao controlada, nunca como usuario
runtime do SyncAgent.

Se o Arpa legado aceitar `postgres` sem senha, isso e risco operacional do
ambiente e excecao temporaria de DBA. Essa condicao pode ser usada somente para
preparar views/usuario read-only quando explicitamente autorizada. Ela nunca
pode ser configurada no SyncAgent, instalador, tray, servico Windows, banco
local ou Control Plane como credencial runtime.

O runtime do SyncAgent deve usar usuario separado, por exemplo
`ararasuite_sync_ro`, com apenas `SELECT` nas views `sync_export`.

Scripts de preparacao como `prepare-arpa-anapolis-pilot.ps1` podem executar DDL
administrativo para criar views/usuario read-only, mas isso e atividade de DBA.
Esses scripts nao fazem `INSERT`, `UPDATE` ou `DELETE` em dados de negocio do
Arpa e nao devem ser executados pelo usuario runtime do SyncAgent.

## Excecao aprovada em 2026-12-04: usuario das views (atualizacao automatica)

Decisao do responsavel pelo produto: o SyncAgent pode recriar as views `sync_export`
sozinho quando sai uma versao nova (SyncAgent 1.6.64), para nao depender de um
"Preparar views" manual com credencial DBA a cada atualizacao.

Para isso existe um **segundo** usuario, separado do usuario runtime:

| | `ararasuite_sync_ro` (runtime) | `ararasuite_sync_ddl` (views) |
|---|---|---|
| Uso | coleta (le as views) | so recriar as views `sync_export` |
| Dados do Arpa | nenhum acesso direto | `SELECT` nas tabelas do schema `public` |
| Escrita em dados (`INSERT`/`UPDATE`/`DELETE`/`TRUNCATE`) | nao | **nao** |
| `CREATE`/`ALTER`/`DROP` | nao | so dentro de `sync_export` (dono do schema) |
| superuser / `CREATEROLE` / `CREATEDB` | nao | nao |

Regras:

- O usuario `ararasuite_sync_ddl` e criado pelo proprio "Preparar views", com a credencial DBA
  informada na hora (que continua nunca sendo gravada), e so quando o operador marca "Deixar o
  agente atualizar as views sozinho". A senha e gerada pelo agente (40 caracteres aleatorios),
  fica cifrada por DPAPI LocalMachine no arquivo de conexoes do agente e nunca vai para o
  navegador, para o ERP, para o CP nem para o log.
- O `SELECT` nas tabelas de `public` e necessario: o dono da view precisa ler as tabelas que
  ela le, e a introspeccao do script so enxerga colunas de tabelas legiveis. E leitura - o
  fluxo continua `Arpa -> SyncAgent -> ERP`, sem escrita no Arpa.
- O usuario runtime continua so com `SELECT` nas views. A coleta nunca usa `ararasuite_sync_ddl`.
- Desligar: rodar "Preparar views" com a opcao desmarcada (o agente apaga a credencial). Para
  remover o usuario do Arpa, o DBA roda `REASSIGN OWNED BY ararasuite_sync_ddl TO postgres;
  DROP OWNED BY ararasuite_sync_ddl; DROP ROLE ararasuite_sync_ddl;`.
- Teste que garante as permissoes: `tests/sync-agent-tests/ArpaViewsAutoUpdateTests.cs`
  (insert/update/delete/truncate/drop/alter nas tabelas do Arpa negados para esse usuario,
  em PostgreSQL 9.6 e 17).

## Desvio registrado em 2026-09-11

Durante uma investigacao para descobrir os nomes reais de tabela/coluna de
vendas/financeiro/cobranca no Anapolis (necessarios para consertar
`infra/arpa/sync-export-views.sql`), foi aplicado no banco `anapolis`,
via DBA (`postgres`):

```sql
GRANT USAGE ON SCHEMA public TO ararasuite_sync_ro;
GRANT SELECT ON ALL TABLES IN SCHEMA public TO ararasuite_sync_ro;
```

Isso da ao usuario runtime `ararasuite_sync_ro` leitura de **todas** as ~880
tabelas do schema `public`, nao so as views `sync_export` aprovadas - viola
a regra deste documento ("`SELECT` nas views/tabelas estritamente
necessarias"). Foi uma decisao explicita do usuario/DBA para viabilizar o
diagnostico (o runtime nao enxergava `information_schema.columns` de tabelas
fora de `sync_export`), nao um acesso concedido pelo SyncAgent.

**Recomendacao**: agora que o schema real ja foi mapeado e portado para o
script de views (1.6.17-1.6.19), revogar o `GRANT` amplo e manter so o que
"Preparar views" concede (`SELECT` nas views `sync_export`):

```sql
REVOKE SELECT ON ALL TABLES IN SCHEMA public FROM ararasuite_sync_ro;
REVOKE USAGE ON SCHEMA public FROM ararasuite_sync_ro;
```

Isso e acao de DBA - executar pelo dashboard/psql, nunca pelo runtime do
SyncAgent nem por um assistente de codigo.
