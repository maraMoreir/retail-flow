# Esquemas XML oficiais da NF-e / NFC-e

Copiados sem alteração do Portal Nacional da NF-e (https://www.nfe.fazenda.gov.br/portal/listaConteudo.aspx?tipoConteudo=BMPFMBoln3w=, "Esquemas XML"):

| Pasta | Pacote | Publicado | Usado para |
|---|---|---|---|
| `PL_010i_v1.02/` | Pacote de Liberação nº 010i v1.02 — NT 2025.002 v1.60 (IBS/CBS) e NT 2026.011 v1.00, só a pasta `NFe` | 07/12/2026 | NFC-e (modelo 65) e NF-e de devolução (modelo 55) |
| `Evento_Canc_PL_v1.01/` | Esquemas XML NF-e / NFC-e — Evento Cancelamento | 21/12/2018 | evento de cancelamento (110111) |

`Fiscal/XsdValidationTests.cs` valida contra eles, no CI, o XML que o RetailFlow gera. Quando o
portal publicar um pacote novo, troque a pasta (sem editar os arquivos) e rode os testes: um
campo que o leiaute passou a exigir aparece como falha de validação, não como rejeição da SEFAZ.

O pacote de inutilização (`inutNFe_v4.00.xsd`) não vem nos pacotes recentes e não está aqui.
