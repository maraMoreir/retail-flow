# ADR-0010 — Particionamento temporal e retenção no PostgreSQL desde o schema inicial

**Status:** Implementado · **Data:** 2026-09-30 · **Revisão:** 2026-12-15
## Contexto

A premissa P4 fala em "milhões de produtos", mas esse não é o problema. Uma tabela
`catalog.products` com 10 milhões de linhas e índice B-tree em SKU resolve lookup em
tempo sub-milissegundo — não exige tratamento nenhum.

O volume real está no que **cresce sem parar**:

| Tabela | Estimativa (500 lojas, 1.000 vendas/dia) | Ano |
|---|---|---|
| `sales.sales` | 500k linhas/dia | ~180M |
| `sales.sale_items` | ~2,5M linhas/dia | ~900M |
| `inventory.movements` | ~2,5M linhas/dia | ~900M |
| `fiscal.documents` | 500k linhas/dia | ~180M |
| `shared.outbox_messages` | alta rotatividade | — |
| `shared.idempotency_keys` | alta rotatividade | — |

Adicionar particionamento depois, com bilhões de linhas em produção, é uma migração longa
e arriscada. Adicionar no schema inicial é escrever uma cláusula a mais.

## Decisão

**Particionamento declarativo por RANGE em `occurred_at`/`created_at`**, granularidade
mensal, nas tabelas de crescimento contínuo:

```sql
create table sales.sale_items (...) partition by range (created_at);
```

**`pg_partman`** gerencia criação antecipada de partições (3 meses à frente) e
desanexação das antigas. Sem isso, alguém esquece de criar a partição do mês que vem e a
escrita falha à meia-noite do dia 1.

**Chave de partição sempre inclui a coluna temporal**, e toda consulta do caminho quente
filtra por período para permitir *partition pruning*. Consulta sem filtro de data varre
todas as partições — precisa ser detectada em revisão de código.

**Retenção por camada:**

| Dado | No OLTP | Depois |
|---|---|---|
| Vendas e itens | 13 meses (comparação ano a ano) | Parquet em object storage |
| Movimentos de estoque | 13 meses | Parquet |
| Documentos fiscais (metadados) | 5 anos | — (obrigação legal) |
| XML fiscal | — | Object storage, 5 anos ([ADR-0006](ADR-0006-fiscal-contexto-isolado.md)) |
| Outbox processada | 7 dias | Descartada |
| Chaves de idempotência | 7 dias | Descartada |

**Réplicas de leitura** para todo relatório. Nenhuma consulta analítica toca o primary.

**`StoreId` em toda tabela transacional**, desde o início — mesmo com rede única. É a chave
natural de distribuição se um dia for preciso particionar por loja além de por data.

## Por quê

**Por que particionar por data e não por loja.** O padrão de acesso dominante é temporal:
"vendas de hoje", "fechamento do mês", "comparativo com o ano passado". Partição temporal
permite *pruning* nessas consultas e, principalmente, torna o expurgo um `DETACH PARTITION`
— operação de metadados, instantânea — em vez de um `DELETE` de milhões de linhas, que
gera bloat, dispara autovacuum agressivo e degrada o banco por horas.

**Por que mensal e não diário.** Diário daria pruning mais fino, mas produz 365 partições
por ano por tabela; o planejador degrada com milhares de partições e a manutenção fica
pesada. Mensal é o equilíbrio para este volume. Reavaliar se uma partição mensal passar de
~50M linhas.

**Por que `pg_partman` e não um script.** Criação de partição é uma tarefa que, quando
falha, quebra a escrita do sistema inteiro à meia-noite do dia 1 do mês. É exatamente o
tipo de coisa que não deve depender de um cron artesanal.

**Por que 13 meses e não 12.** Comparação ano a ano precisa do mês equivalente do ano
anterior disponível. Com 12 meses exatos, o comparativo de janeiro perde janeiro anterior
no dia 1º.

**Por que Parquet em object storage.** Dado histórico é lido raramente e sempre em varredura
analítica. Parquet colunar comprimido custa uma fração do armazenamento em bloco do banco e
é consultável direto por ferramentas analíticas, sem restaurar para o OLTP.

**Por que `StoreId` em tudo.** Custa 16 bytes por linha agora. Se um dia for preciso
distribuir por loja (sharding ou Citus), a coluna já existe e já está preenchida
historicamente — o que é a parte cara de adicionar depois.

## Alternativas descartadas

- **Sem particionamento, resolver quando doer.** Rejeitada: a migração com bilhões de
  linhas em produção é longa, arriscada e provavelmente exige janela de indisponibilidade.
- **Particionar por hash de `store_id`.** Rejeitada: não ajuda o padrão de acesso temporal
  e torna o expurgo por idade impossível.
- **Arquivar para outro banco relacional.** Rejeitada: custo alto para dado raramente lido.
- **TimescaleDB.** Interessante para a parte de séries temporais, mas adiciona uma extensão
  e um modelo mental para um problema que o particionamento nativo resolve.

## Consequências

**Positivas**
- Expurgo instantâneo por `DETACH PARTITION`.
- `VACUUM` e reindexação operam por partição, em janelas menores.
- Consultas filtradas por período varrem uma fração dos dados.

**Negativas**
- **Índice único precisa incluir a chave de partição.** Isso altera o modelo: chaves
  primárias viram compostas com a coluna temporal. Afeta como o EF Core mapeia os
  agregados e é a maior fricção prática desta decisão.
- **Chave estrangeira apontando para tabela particionada tem limitações.** Algumas
  referências viram validação de aplicação em vez de constraint. Perda real de garantia.
- Consulta sem filtro de data varre tudo e fica mais lenta que numa tabela normal.
  Precisa de disciplina e de detecção em revisão.
- `pg_partman` é uma dependência de extensão a mais para instalar e versionar.
- Arquivamento em Parquet é um pipeline novo para construir, testar e monitorar.

## Revisão 2026-12-15 — o job de partições, sem pg_partman

O `pg_partman` não vem na imagem oficial do PostgreSQL e exigiria uma imagem própria em
todo ambiente. O mesmo trabalho é feito por `PartitionMaintenance`, na Api (o host dono das
migrações), ao subir, a cada seis horas e no `--migrate` de cada deploy:

- **Encontra as tabelas no catálogo**: toda tabela particionada por mês numa coluna de data.
  Não há lista para manter em dia com as migrações.
- **Cria o mês corrente e os três seguintes.** Linhas que já caíram na DEFAULT daquele mês
  entram na partição nova na mesma transação, porque o PostgreSQL recusa anexar uma partição
  cujo intervalo a DEFAULT ainda tem. A partição nova recebe a política de tenant quando a
  tabela-mãe tem RLS ([ADR-0014](ADR-0014-tenantid-dormente.md)).
- **Arquiva o que passou da retenção**: 13 meses, e 60 para `fiscal.documents`
  (configurável em `Partitions`). A partição é desanexada e vai para o schema `archive`,
  fora de toda consulta e do alcance do papel de aplicação. **Não é apagada**: exportar para
  Parquet e descartar é decisão de quem opera.

Uma transação por tabela, sob advisory lock de transação: réplicas não disputam, e o pool do
PgBouncer não atrapalha. Antes do job, só novembro e dezembro de 2026 tinham partição: a
partir de 1º de janeiro tudo iria para a DEFAULT.

Fica de fora: a exportação para Parquet e o descarte do arquivo, e as réplicas de leitura.

## Revisão 2026-12-15 (2) — exportação para Parquet

A camada fria existe. Um segundo job na Api (`PartitionExporter`, seção `ArchiveExport`)
pega cada tabela do schema `archive` ainda não exportada e:

- **Grava em Parquet** com zstd, em grupos de 50 mil linhas e memória constante. Cada coluna
  mantém o tipo do PostgreSQL: `numeric(p,s)` vira decimal com a mesma precisão, datas e
  instantes continuam datas e instantes, e o resto (uuid, texto, jsonb) vai como texto.
- **Envia ao object storage** em `partitions/<schema>.<tabela>/<aaaa_mm>.parquet`, o mesmo
  SeaweedFS que guarda o XML fiscal.
- **Só conta depois de conferido.** A contagem da tabela, as linhas lidas e o rodapé do
  próprio arquivo precisam bater, e o objeto guardado precisa ter o tamanho do arquivo. Essa
  conferência pegou um defeito real no primeiro teste: o SDK da AWS envia o corpo em
  "aws-chunked" por padrão, e o SeaweedFS guardava as marcações junto com o conteúdo. O envio
  agora é corpo simples, como já era no XML fiscal.
- **Registra em `archive.exports`** a chave, as linhas, os bytes e o SHA-256. Uma partição é
  exportada uma vez só.

Roda como owner, com `row_security` desligado na sessão. Um papel que não enxergue todos os
tenants falha aqui, em vez de exportar só uma parte das linhas.

**O descarte continua sendo de quem opera.** Por padrão a tabela fica no schema `archive`
depois de exportada. Com `ArchiveExport:DropAfterExport`, ela sai do banco na mesma transação
que registra a exportação, e só depois da conferência. Ligado em dev e no staging; desligado
por padrão, porque sem object storage não há para onde mandar.

Cobertura: `PartitionExportTests`.

## Revisão 2026-12-15 (3) — réplica de leitura

Existe uma réplica por streaming replication em dev e no staging (`postgres-replica`). O
primário aceita conexões de replicação (um `pg_hba.conf` próprio, porque o "all" da imagem
não cobre replicação) e guarda WAL para a réplica alcançar depois de uma pausa. A réplica se
clona com `pg_basebackup` num volume vazio e roda como hot standby: só leitura, com os
mesmos papéis e as mesmas políticas de RLS. O `SET LOCAL` do tenant funciona num standby.

Na aplicação, `TenantDatabase.ForRead` abre as leituras do tenant em
`ConnectionStrings:PostgresRead`. Sem essa string, lê do primário, então nada muda onde não
houver réplica. **Vão para a réplica só as leituras que podem estar um instante atrasadas:**

- **o feed de catálogo das lojas**, que todo Edge consulta a cada ciclo. Uma réplica
  atrasada só adia a mudança para a consulta seguinte: a marca d'água sai das mesmas
  leituras, então nada é pulado;
- **a saúde da rede no Admin**, só leitura e atualizada pela própria tela.

Ficam no primário as escritas e toda leitura que precisa ver a própria escrita, como as
filas do Admin, que recarregam logo depois de uma conclusão. A listagem de catálogo do Admin
também fica: é uma consulta EF cheia de filtros e não justifica a reescrita.

Cobertura: `RowLevelSecurityTests.TheReadPath_GoesToTheReadConnection_UnderTheSamePolicies_AndFallsBackToTheAppOne`.
A suíte da Api inteira roda com uma string de leitura própria, apontada para o banco do
teste, nunca para a réplica de dev.
