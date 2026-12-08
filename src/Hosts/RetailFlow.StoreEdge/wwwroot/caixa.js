// Till app (CRONOGRAMA phase 9). Talks only to the Store Edge's Local API, on the same
// origin - so it keeps selling with the store's internet link down. The cart lives here,
// at the till (ADR-0029); the Edge prices it, takes the payment and issues the NFC-e.
'use strict';

const API = '/local/v1';
const SESSAO = 'rf.caixa.sessao';

const moeda = new Intl.NumberFormat('pt-BR', { style: 'currency', currency: 'BRL' });
const numero = new Intl.NumberFormat('pt-BR', { maximumFractionDigits: 3 });
const $ = (id) => document.getElementById(id);

const MEIOS = { cash: 'Dinheiro', credit: 'Crédito', debit: 'Débito', pix: 'Pix', store_credit: 'Crédito da loja' };
const CARTAO = new Set(['credit', 'debit', 'pix']);

const estado = {
    sessao: lerSessao(),
    itens: [],            // { product, quantity } - the order is the NFC-e's item order
    cotacao: null,        // the Edge's answer to /quote for the current cart
    cancelamentos: [],    // { item, product, motivo } - kept for the sale's audit trail
    pagamento: null,      // { saleId, tenders: [] } - the id survives retries, so a retry never sells twice
    resultados: [],
    escolhido: -1,
    qtdPendente: null,
    ultimaEmissao: null,
    edgeNoAr: true,
};

// --- ids ---------------------------------------------------------------------------

/** A random id. crypto.randomUUID needs a secure context, which a till on the store's LAN is not. */
function novoId() {
    if (crypto.randomUUID && window.isSecureContext) return crypto.randomUUID();
    const b = crypto.getRandomValues(new Uint8Array(16));
    b[6] = (b[6] & 0x0f) | 0x40;
    b[8] = (b[8] & 0x3f) | 0x80;
    const h = [...b].map((x) => x.toString(16).padStart(2, '0')).join('');
    return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}

/** The same id for the same badge number on every till, until people come from Keycloak (ADR-0036). */
function idDaMatricula(matricula) {
    const texto = `retailflow:operador:${matricula.trim()}`;
    const partes = [0x811c9dc5, 0x01000193, 0x9e3779b9, 0x85ebca6b].map((semente) => {
        let h = semente >>> 0;
        for (const c of texto) h = Math.imul(h ^ c.charCodeAt(0), 0x01000193) >>> 0;
        return h.toString(16).padStart(8, '0');
    });
    const h = partes.join('');
    return `${h.slice(0, 8)}-${h.slice(8, 12)}-8${h.slice(13, 16)}-a${h.slice(17, 20)}-${h.slice(20, 32)}`;
}

// --- helpers -----------------------------------------------------------------------

function lerDecimal(texto) {
    const t = String(texto ?? '').trim().replace(/\s|R\$/g, '');
    if (!t) return null;
    const normal = t.includes(',') ? t.replace(/\./g, '').replace(',', '.') : t;
    const n = Number(normal);
    return Number.isFinite(n) ? n : null;
}

const centavos = (v) => Math.round(v * 100) / 100;

function hoje() {
    const d = new Date();
    return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

function lerSessao() {
    try { return JSON.parse(localStorage.getItem(SESSAO)); } catch { return null; }
}

function gravarSessao(s) {
    estado.sessao = s;
    if (s) localStorage.setItem(SESSAO, JSON.stringify(s));
    else localStorage.removeItem(SESSAO);
}

function escapar(t) {
    return String(t ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}

function aviso(texto, tipo = '') {
    const el = document.createElement('div');
    el.className = `toast ${tipo}`;
    el.textContent = texto;
    $('avisos').append(el);
    setTimeout(() => el.remove(), tipo === 'erro' ? 6000 : 3500);
}

/** What the Edge refused, in the operator's words. */
function explicar(r) {
    const p = r.problem ?? {};
    const conhecidos = {
        'sales.unpriced': 'Item sem preço vigente nesta loja. Chame o gerente.',
        'sales.not_in_replica': 'Produto ainda não liberado para venda nesta loja: falta a classificação fiscal (NCM) no ERP.',
        'cashier.register_busy': 'Este caixa já está aberto.',
        'sales.duplicate_transaction': 'Esta venda já foi registrada.',
        'cashier.session_not_found': 'O caixa não está aberto neste servidor. Abra o caixa de novo.',
        'cashier.concurrent_update': 'O caixa foi alterado ao mesmo tempo em outro lugar. Tente de novo.',
        'fiscal.numbers_exhausted': 'Acabaram os números de NFC-e deste caixa. Chame o suporte.',
        'fiscal.rejected': 'A SEFAZ recusou a nota.',
    };
    const base = conhecidos[p.title] ?? p.title ?? `Erro ${r.status}`;
    return p.detail && !conhecidos[p.title] ? `${base}: ${p.detail}` : p.title === 'fiscal.rejected' ? `${base} ${p.detail ?? ''}` : base;
}

async function api(metodo, caminho, corpo) {
    let resposta;
    try {
        resposta = await fetch(API + caminho, {
            method: metodo,
            headers: corpo === undefined ? {} : { 'Content-Type': 'application/json' },
            body: corpo === undefined ? undefined : JSON.stringify(corpo),
        });
    } catch {
        marcarEdge(false);
        return { ok: false, status: 0, problem: { title: 'O servidor da loja não respondeu. Confira o cabo de rede do caixa e tente de novo.' } };
    }

    marcarEdge(true);
    const texto = await resposta.text();
    let dados = null;
    try { dados = texto ? JSON.parse(texto) : null; } catch { dados = null; }
    return resposta.ok ? { ok: true, status: resposta.status, data: dados } : { ok: false, status: resposta.status, problem: dados };
}

// --- screens -----------------------------------------------------------------------

function mostrar(tela) {
    for (const id of ['abertura', 'venda', 'recibo']) $(id).hidden = id !== tela;
    desenharTopo();
    if (tela === 'abertura') {
        $('ab-caixa').value = localStorage.getItem('rf.caixa.ultimo') ?? 'CX01';
        $('ab-operador').focus();
    }
    if (tela === 'venda') $('entrada').focus();
    if (tela === 'recibo') $('nova-venda').focus();
}

const telaAtual = () => ['abertura', 'venda', 'recibo'].find((id) => !$(id).hidden);

function desenharTopo() {
    const s = estado.sessao;
    $('contexto').innerHTML = s
        ? `Caixa <strong>${escapar(s.registerId)}</strong> · Operador <strong>${escapar(s.operador)}</strong> · Dia ${s.businessDate.split('-').reverse().join('/')}`
        : 'Caixa fechado';

    const chips = [];
    chips.push(estado.edgeNoAr
        ? '<span class="chip">Servidor da loja no ar</span>'
        : '<span class="chip urgente">Servidor da loja sem resposta</span>');
    if (estado.ultimaEmissao === 'contingency') chips.push('<span class="chip atencao">Última NFC-e em contingência</span>');
    $('situacao').innerHTML = chips.join('');
}

function marcarEdge(noAr) {
    if (estado.edgeNoAr === noAr) return;
    estado.edgeNoAr = noAr;
    desenharTopo();
}

function relogio() {
    $('relogio').textContent = new Date().toLocaleTimeString('pt-BR', { hour: '2-digit', minute: '2-digit' });
}

// --- opening -----------------------------------------------------------------------

async function abrirCaixa(ev) {
    ev.preventDefault();
    const registerId = $('ab-caixa').value.trim().toUpperCase();
    const operador = $('ab-operador').value.trim();
    const fundo = lerDecimal($('ab-fundo').value);
    if (!registerId || !operador || fundo === null || fundo < 0) {
        aviso('Preencha caixa, operador e o fundo de troco (pode ser 0).', 'erro');
        return;
    }

    const sessao = { sessionId: novoId(), registerId, operador, operatorId: idDaMatricula(operador), businessDate: hoje() };
    const r = await api('POST', '/cash-sessions', {
        sessionId: sessao.sessionId, registerId, operatorId: sessao.operatorId, businessDate: sessao.businessDate, openingFloat: centavos(fundo),
    });
    if (!r.ok) {
        if (r.problem?.title === 'cashier.register_busy') await retomar(registerId, operador);
        else aviso(explicar(r), 'erro');
        return;
    }

    localStorage.setItem('rf.caixa.ultimo', registerId);
    gravarSessao(sessao);
    $('form-abertura').reset();
    aviso(`Caixa ${registerId} aberto com ${moeda.format(fundo)} de troco.`);
    novaVenda();
}

/**
 * The register already has an open session - this screen lost it (a reload, another
 * browser). Only the operator who opened it may take it back: another badge is the
 * "lock between operators" - they close it, then open their own.
 */
async function retomar(registerId, operador) {
    const r = await api('GET', `/registers/${encodeURIComponent(registerId)}/session`);
    if (!r.ok) {
        aviso(explicar(r), 'erro');
        return;
    }

    if (r.data.operatorId !== idDaMatricula(operador)) {
        aviso(`O caixa ${registerId} está aberto por outro operador. Ele precisa fechar o caixa antes.`, 'erro');
        return;
    }

    localStorage.setItem('rf.caixa.ultimo', registerId);
    gravarSessao({ sessionId: r.data.sessionId, registerId, operador, operatorId: r.data.operatorId, businessDate: r.data.businessDate });
    $('form-abertura').reset();
    aviso(r.data.status === 'closing'
        ? `Caixa ${registerId} retomado. O fechamento já tinha começado: termine com F10.`
        : `Caixa ${registerId} retomado - ele já estava aberto.`);
    novaVenda();
}

/** A session remembered by this browser that the Edge no longer has open goes back to the opening screen. */
async function conferirSessao() {
    const s = estado.sessao;
    if (!s) return;
    const r = await api('GET', `/registers/${encodeURIComponent(s.registerId)}/session`);
    if (r.status === 404 || (r.ok && r.data.sessionId !== s.sessionId)) {
        gravarSessao(null);
        mostrar('abertura');
    }
}

// --- sale --------------------------------------------------------------------------

function novaVenda() {
    estado.itens = [];
    estado.cotacao = null;
    estado.cancelamentos = [];
    estado.pagamento = null;
    desenharCarrinho();
    mostrar('venda');
}

async function lancar(ev) {
    ev?.preventDefault();
    const texto = $('entrada').value.trim();
    if (!texto) return;

    const m = /^(\d+(?:[.,]\d+)?)\s*\*\s*(.+)$/.exec(texto);
    const quantidade = m ? lerDecimal(m[1]) : null;
    const busca = (m ? m[2] : texto).trim();
    if (m && !(quantidade > 0)) {
        aviso('Quantidade inválida.', 'erro');
        return;
    }

    const r = await api('GET', `/products?q=${encodeURIComponent(busca)}`);
    if (!r.ok) {
        aviso(explicar(r), 'erro');
        return;
    }

    const achados = r.data ?? [];
    if (achados.length === 0) {
        aviso(`Nada encontrado para “${busca}”.`, 'erro');
        $('entrada').select();
        return;
    }

    const exatos = achados.filter((p) => p.gtin === busca || p.code.toUpperCase() === busca.toUpperCase());
    if (exatos.length === 1 || achados.length === 1) {
        $('entrada').value = '';
        await escolher(exatos[0] ?? achados[0], quantidade);
        return;
    }

    estado.qtdPendente = quantidade;
    mostrarResultados(achados);
}

function mostrarResultados(lista) {
    estado.resultados = lista;
    estado.escolhido = 0;
    $('lista-resultados').innerHTML = lista.map((p, i) => `
        <li role="option" data-i="${i}" aria-selected="${i === 0}">
            <span><strong>${escapar(p.description)}</strong><span class="codigo suave"> ${escapar(p.code)}${p.gtin ? ' · ' + escapar(p.gtin) : ''}</span></span>
            <span class="suave">${escapar(p.unit)}</span>
            ${p.unitPrice == null ? '<span class="sem-preco">sem preço</span>' : `<strong>${moeda.format(p.unitPrice)}</strong>`}
        </li>`).join('');
    $('resultados').hidden = false;
}

function fecharResultados() {
    $('resultados').hidden = true;
    estado.resultados = [];
    estado.escolhido = -1;
    $('entrada').focus();
}

function moverEscolha(passo) {
    const n = estado.resultados.length;
    if (!n) return;
    estado.escolhido = (estado.escolhido + passo + n) % n;
    $('lista-resultados').querySelectorAll('li').forEach((li, i) => {
        li.setAttribute('aria-selected', String(i === estado.escolhido));
        if (i === estado.escolhido) li.scrollIntoView({ block: 'nearest' });
    });
}

async function escolher(produto, quantidade) {
    fecharResultados();
    $('entrada').value = '';
    if (produto.unitPrice == null) {
        aviso(`${produto.description} está sem preço vigente nesta loja. Chame o gerente.`, 'erro');
        return;
    }

    let qtd = quantidade;
    if (qtd == null && produto.unit === 'KG') {
        const resposta = await perguntar({
            titulo: `Peso de ${produto.description}`,
            texto: 'Leia o peso na balança.',
            campos: [{ id: 'peso', rotulo: 'Peso (kg)', tipo: 'decimal' }],
        });
        if (!resposta) return;
        qtd = lerDecimal(resposta.peso);
        if (!(qtd > 0)) {
            aviso('Peso inválido.', 'erro');
            return;
        }
    }

    estado.itens.push({ product: produto.code, quantity: qtd ?? 1 });
    await cotar();
}

async function cotar() {
    if (estado.itens.length === 0) {
        estado.cotacao = null;
        desenharCarrinho();
        return;
    }

    const r = await api('POST', '/quote', { lines: estado.itens });
    if (!r.ok) {
        aviso(explicar(r), 'erro');
        return;
    }

    estado.cotacao = r.data;
    if (r.data.unpriced?.length) aviso(`Sem preço vigente: ${r.data.unpriced.join(', ')}. Cancele o item.`, 'erro');
    desenharCarrinho();
}

function desenharCarrinho(destacar = null) {
    const linhas = estado.cotacao?.lines ?? [];
    const ultimo = destacar ?? linhas.length;
    $('itens').innerHTML = linhas.map((l) => `
        <tr class="${l.number === ultimo ? 'ultimo' : ''}" data-n="${l.number}">
            <td class="n">${l.number}</td>
            <td>
                ${escapar(l.description)}
                <span class="codigo">${escapar(l.product)}</span>
                ${l.promotions.length ? `<span class="oferta">OFERTA</span>` : ''}
                ${l.discount > 0 ? `<span class="desconto">desconto −${moeda.format(l.discount)}</span>` : ''}
            </td>
            <td class="num">${numero.format(l.quantity)} ${escapar(l.unit)}</td>
            <td class="num">${moeda.format(l.unitPrice)}</td>
            <td class="num"><strong>${moeda.format(l.net)}</strong></td>
        </tr>`).join('');
    $('carrinho-vazio').hidden = linhas.length > 0;
    $('itens').lastElementChild?.scrollIntoView({ block: 'nearest' });

    const total = estado.cotacao?.total ?? 0;
    const desconto = estado.cotacao?.discount ?? 0;
    $('total').textContent = moeda.format(total);
    $('resumo').textContent = linhas.length === 1 ? '1 item' : `${linhas.length} itens`;
    $('economia').hidden = !(desconto > 0);
    $('economia').textContent = `Economia de ${moeda.format(desconto)}`;
}

async function cancelarItem() {
    if (!estado.itens.length) {
        aviso('Não há item para cancelar.', 'erro');
        return;
    }

    desenharCarrinho(estado.itens.length);
    const r = await perguntar({
        titulo: 'Cancelar item',
        texto: 'O cancelamento fica registrado com o motivo.',
        campos: [
            { id: 'item', rotulo: 'Número do item', tipo: 'decimal', valor: String(estado.itens.length) },
            { id: 'motivo', rotulo: 'Motivo', opcoes: ['Desistência do cliente', 'Registro errado', 'Produto avariado', 'Preço divergente na gôndola'] },
        ],
        validar: (v) => {
            const n = Number(v.item);
            return Number.isInteger(n) && n >= 1 && n <= estado.itens.length ? null : `Informe um item de 1 a ${estado.itens.length}.`;
        },
    });
    if (!r) {
        desenharCarrinho();
        $('entrada').focus();
        return;
    }

    const n = Number(r.item);
    const [removido] = estado.itens.splice(n - 1, 1);
    estado.cancelamentos.push({ item: n, product: removido.product, motivo: r.motivo });
    await cotar();
    aviso(`Item ${n} cancelado: ${r.motivo}.`);
    $('entrada').focus();
}

async function cancelarVenda() {
    if (!estado.itens.length) return;
    if (estado.pagamento?.tenders.some((t) => CARTAO.has(t.method))) {
        aviso('Há cartão ou Pix aprovado nesta venda: o estorno pelo TEF ainda não está disponível no caixa. Finalize a venda e faça a devolução.', 'erro');
        return;
    }

    const r = await perguntar({
        titulo: 'Cancelar a venda inteira?',
        texto: `${estado.itens.length} itens, ${moeda.format(estado.cotacao?.total ?? 0)}. Nada foi emitido ainda.`,
        campos: [{ id: 'motivo', rotulo: 'Motivo', opcoes: ['Desistência do cliente', 'Cliente sem dinheiro suficiente', 'Registro errado'] }],
        ok: 'Cancelar venda',
        perigo: true,
    });
    if (!r) return;
    aviso('Venda cancelada.');
    novaVenda();
}

// --- payment -----------------------------------------------------------------------

const totalVenda = () => estado.cotacao?.total ?? 0;
const recebido = () => centavos((estado.pagamento?.tenders ?? []).reduce((s, t) => s + t.amount, 0));
const falta = () => centavos(Math.max(0, totalVenda() - recebido()));

function abrirPagamento() {
    if (!estado.itens.length) {
        aviso('Lance ao menos um item antes do pagamento.', 'erro');
        return;
    }
    if (estado.cotacao?.unpriced?.length) {
        aviso('Há item sem preço vigente. Cancele-o antes de receber.', 'erro');
        return;
    }

    estado.pagamento ??= { saleId: novoId(), tenders: [] };
    $('pag-erro').textContent = '';
    desenharPagamento();
    $('pagamento').showModal();
    $('pag-valor').focus();
    $('pag-valor').select();
}

function desenharPagamento() {
    const total = totalVenda();
    const rec = recebido();
    const troco = centavos(rec - total);
    $('pag-total').textContent = moeda.format(total);
    $('pag-recebido').textContent = moeda.format(rec);
    $('pag-falta-rotulo').textContent = troco > 0 ? 'Troco' : 'Falta';
    $('pag-falta').textContent = moeda.format(troco > 0 ? troco : falta());
    $('pag-valor').value = falta() > 0 ? falta().toFixed(2).replace('.', ',') : '';
    $('pag-lista').innerHTML = estado.pagamento.tenders.map((t, i) => `
        <li>
            <span><strong>${MEIOS[t.method]}</strong> ${t.acquirerNsu ? `<small>NSU ${escapar(t.acquirerNsu)} · aut. ${escapar(t.authorizationCode ?? '-')}</small>` : ''}</span>
            <span>${moeda.format(t.amount)} ${CARTAO.has(t.method) ? '' : `<button type="button" data-remover="${i}">remover</button>`}</span>
        </li>`).join('');
    $('pag-finalizar').disabled = rec < total || total <= 0;
}

function meioEscolhido() {
    return document.querySelector('input[name="meio"]:checked').value;
}

async function adicionarPagamento() {
    $('pag-erro').textContent = '';
    const metodo = meioEscolhido();
    const valor = lerDecimal($('pag-valor').value) ?? falta();
    if (!(valor > 0)) {
        $('pag-erro').textContent = falta() > 0 ? 'Informe o valor.' : 'A venda já está paga. Finalize com F4.';
        return;
    }
    if (metodo !== 'cash' && centavos(valor) > falta()) {
        $('pag-erro').textContent = `${MEIOS[metodo]} não pode passar do que falta (${moeda.format(falta())}). Só dinheiro tem troco.`;
        return;
    }

    const tender = { method: metodo, amount: centavos(valor) };
    if (CARTAO.has(metodo)) {
        $('pag-erro').textContent = 'Aguardando o pinpad…';
        const r = await api('POST', '/tef/authorize', { key: novoId(), method: metodo, amount: tender.amount });
        if (!r.ok) {
            $('pag-erro').textContent = r.status === 402
                ? `Não aprovado: ${r.problem?.detail ?? 'peça outra forma de pagamento'}.`
                : explicar(r);
            return;
        }
        $('pag-erro').textContent = '';
        tender.acquirerNsu = r.data.acquirerNsu;
        tender.tefTransactionId = r.data.concentratorTransactionId;
        tender.authorizationCode = r.data.authorizationCode;
    }

    estado.pagamento.tenders.push(tender);
    desenharPagamento();
    if (recebido() >= totalVenda()) $('pag-finalizar').focus();
    else $('pag-valor').select();
}

async function finalizar() {
    if ($('pag-finalizar').disabled) return;
    const cpf = $('pag-cpf').value.replace(/\D/g, '');
    if (cpf && cpf.length !== 11) {
        $('pag-erro').textContent = 'CPF deve ter 11 dígitos, ou deixe em branco.';
        return;
    }

    $('pag-finalizar').disabled = true;
    $('pag-erro').textContent = 'Emitindo a NFC-e…';
    const corpo = {
        saleId: estado.pagamento.saleId,
        registerId: estado.sessao.registerId,
        lines: estado.itens,
        payments: estado.pagamento.tenders,
        consumerCpf: cpf || null,
    };
    const r = await api('POST', '/sales', corpo);
    if (!r.ok) {
        $('pag-finalizar').disabled = false;
        $('pag-erro').textContent = r.status === 0
            ? `${explicar(r)} Pode tentar de novo: a venda não será duplicada.`
            : explicar(r);
        if (r.problem?.title === 'cashier.session_not_found') sessaoPerdida();
        return;
    }

    $('pagamento').close();
    $('pag-cpf').value = '';
    mostrarRecibo(r.data, corpo);
}

// --- receipt -----------------------------------------------------------------------

function mostrarRecibo(venda, corpo) {
    estado.ultimaEmissao = venda.emission;
    const linhas = estado.cotacao.lines;
    const chave = venda.accessKey.replace(/(\d{4})(?=\d)/g, '$1 ');
    const contingencia = venda.emission === 'contingency';

    const itens = linhas.map((l) =>
        `${String(l.number).padStart(3, '0')} ${escapar(l.description)}\n` +
        `    ${numero.format(l.quantity)} ${escapar(l.unit)} x ${moeda.format(l.unitPrice)} = ${moeda.format(l.gross)}` +
        (l.discount > 0 ? `\n    desconto -${moeda.format(l.discount)}` : '')).join('\n');
    const pagos = corpo.payments.map((t) => `${MEIOS[t.method].padEnd(18)}${moeda.format(t.amount).padStart(14)}`).join('\n');

    $('cupom').innerHTML =
        `<span class="centro forte">RETAILFLOW · LOJA</span>` +
        `<span class="centro">DANFE NFC-e - Documento Auxiliar da\nNota Fiscal de Consumidor Eletrônica</span><hr>` +
        (contingencia ? `<span class="contingencia">EMITIDA EM CONTINGÊNCIA\nPendente de autorização</span>` : '') +
        `${itens}<hr>` +
        `QTD. TOTAL DE ITENS${String(linhas.length).padStart(14)}\n` +
        (estado.cotacao.discount > 0 ? `DESCONTOS${('-' + moeda.format(estado.cotacao.discount)).padStart(24)}\n` : '') +
        `<span class="forte">VALOR A PAGAR${moeda.format(venda.total).padStart(20)}</span>\n` +
        `${pagos}\n` +
        (venda.change > 0 ? `TROCO${moeda.format(venda.change).padStart(28)}\n` : '') +
        `<hr>Consulte pela chave de acesso em\n${escapar(venda.consultationUrl)}\n<span class="forte">${chave}</span>\n` +
        (corpo.consumerCpf ? `CONSUMIDOR CPF ${corpo.consumerCpf.replace(/(\d{3})(\d{3})(\d{3})(\d{2})/, '$1.$2.$3-$4')}\n` : 'CONSUMIDOR NÃO IDENTIFICADO\n') +
        (venda.protocol ? `Protocolo de autorização ${escapar(venda.protocol)}\n` : '') +
        `<hr><span class="centro">Venda ${escapar(venda.transactionKey)}</span>`;

    $('aviso-contingencia').hidden = !contingencia;
    $('troco-final').innerHTML = venda.change > 0
        ? `<span>Troco</span><strong>${moeda.format(venda.change)}</strong>`
        : `<span>Total pago</span><strong>${moeda.format(venda.total)}</strong>`;
    mostrar('recibo');
}

// --- drawer: movements and closing -------------------------------------------------

async function movimento() {
    const r = await perguntar({
        titulo: 'Sangria ou suprimento',
        texto: 'Precisa da matrícula de quem autoriza - outra pessoa, não o operador.',
        campos: [
            { id: 'tipo', rotulo: 'Tipo', opcoes: ['Sangria (retirar da gaveta)', 'Suprimento (colocar na gaveta)'] },
            { id: 'valor', rotulo: 'Valor (R$)', tipo: 'decimal' },
            { id: 'motivo', rotulo: 'Motivo', valor: '' },
            { id: 'autoriza', rotulo: 'Matrícula de quem autoriza', tipo: 'decimal' },
        ],
        validar: (v) => {
            if (!(lerDecimal(v.valor) > 0)) return 'Informe o valor.';
            if (!v.motivo.trim()) return 'Informe o motivo.';
            if (!v.autoriza.trim()) return 'Informe quem autoriza.';
            if (v.autoriza.trim() === estado.sessao.operador) return 'Quem autoriza não pode ser o próprio operador.';
            return null;
        },
    });
    if (!r) return;

    const sangria = r.tipo.startsWith('Sangria');
    const resposta = await api('POST', `/cash-sessions/${estado.sessao.sessionId}/movements`, {
        kind: sangria ? 'withdrawal' : 'supply',
        amount: centavos(lerDecimal(r.valor)),
        reason: r.motivo.trim(),
        authorizedBy: idDaMatricula(r.autoriza),
    });
    if (!resposta.ok) {
        aviso(explicar(resposta), 'erro');
        if (resposta.problem?.title === 'cashier.session_not_found') sessaoPerdida();
        return;
    }
    aviso(`${sangria ? 'Sangria' : 'Suprimento'} de ${moeda.format(lerDecimal(r.valor))} registrado.`);
    $('entrada').focus();
}

const METODOS_CONTAGEM = ['cash', 'credit', 'debit', 'pix'];

async function fecharCaixa() {
    if (estado.itens.length) {
        aviso('Finalize ou cancele a venda em andamento antes de fechar o caixa.', 'erro');
        return;
    }

    const dialogo = $('fechamento');
    const corpo = $('fech-corpo');
    const rodape = $('fech-rodape');
    const erro = $('fech-erro');
    erro.textContent = '';

    corpo.innerHTML = `
        <p>A conferência é <strong>cega</strong>: conte a gaveta e os comprovantes e informe o que contou. Só depois o sistema mostra o que esperava.</p>
        <p class="suave">A partir daqui o caixa não aceita mais vendas.</p>`;
    rodape.innerHTML = `<button type="button" data-f="cancelar"><kbd>Esc</kbd>Voltar</button><button type="button" class="primario" data-f="comecar">Começar a contagem</button>`;
    dialogo.showModal();
    rodape.querySelector('[data-f="comecar"]').focus();

    const passo = await new Promise((resolve) => {
        rodape.onclick = (e) => resolve(e.target.closest('button')?.dataset.f);
        dialogo.oncancel = () => resolve('cancelar');
    });
    if (passo !== 'comecar') {
        dialogo.close();
        $('entrada').focus();
        return;
    }

    const inicio = await api('POST', `/cash-sessions/${estado.sessao.sessionId}/closing`);
    // A closing already begun (a restart in the middle of the count) carries on from the count.
    if (!inicio.ok && inicio.status !== 409 && inicio.status !== 422) {
        erro.textContent = explicar(inicio);
        if (inicio.problem?.title === 'cashier.session_not_found') { dialogo.close(); sessaoPerdida(); }
        return;
    }

    corpo.innerHTML = `<div class="contagem">${METODOS_CONTAGEM.map((m) => `
        <label>${MEIOS[m]} (R$)<input data-m="${m}" inputmode="decimal" placeholder="0,00" /></label>`).join('')}</div>`;
    rodape.innerHTML = `<span></span><button type="button" class="primario" data-f="declarar">Informar contagem</button>`;
    corpo.querySelector('input').focus();

    let contagem;
    for (;;) {
        const acao = await new Promise((resolve) => {
            rodape.onclick = (e) => resolve(e.target.closest('button')?.dataset.f);
            dialogo.oncancel = (e) => e.preventDefault(); // the count has begun: it is finished, not abandoned
            corpo.onkeydown = (e) => { if (e.key === 'Enter') { e.preventDefault(); resolve('declarar'); } };
        });
        if (acao !== 'declarar') continue;

        const declarado = {};
        for (const input of corpo.querySelectorAll('input[data-m]')) declarado[input.dataset.m] = centavos(lerDecimal(input.value) ?? 0);
        const r = await api('POST', `/cash-sessions/${estado.sessao.sessionId}/count`, { declared: declarado });
        if (r.ok) { contagem = r.data; break; }
        erro.textContent = explicar(r);
    }

    erro.textContent = '';
    const diferente = contagem.counts.some((c) => c.difference !== 0);
    corpo.innerHTML = `
        <table class="conferencia">
            <thead><tr><th>Forma</th><th>Contado</th><th>Esperado</th><th>Diferença</th></tr></thead>
            <tbody>${contagem.counts.map((c) => `
                <tr><td>${MEIOS[c.method] ?? c.method}</td><td>${moeda.format(c.declared)}</td><td>${moeda.format(c.expected)}</td>
                <td class="${c.difference === 0 ? 'bateu' : 'diferenca'}">${c.difference === 0 ? 'bateu' : moeda.format(c.difference)}</td></tr>`).join('')}
            </tbody>
        </table>
        ${diferente ? `<label>Justificativa da diferença<input id="fech-justificativa" maxlength="300" /></label>` : '<p>Tudo bateu.</p>'}`;
    rodape.innerHTML = `<span></span><button type="button" class="primario" data-f="fechar">Fechar caixa</button>`;
    (corpo.querySelector('#fech-justificativa') ?? rodape.querySelector('button')).focus();

    for (;;) {
        await new Promise((resolve) => {
            rodape.onclick = (e) => { if (e.target.closest('button')?.dataset.f === 'fechar') resolve(); };
            corpo.onkeydown = (e) => { if (e.key === 'Enter') { e.preventDefault(); resolve(); } };
        });
        const justificativa = corpo.querySelector('#fech-justificativa')?.value.trim() || null;
        const r = await api('POST', `/cash-sessions/${estado.sessao.sessionId}/close`, { justification: justificativa });
        if (r.ok) break;
        erro.textContent = r.status === 422 && !justificativa
            ? 'A diferença passa da tolerância: escreva a justificativa.'
            : explicar(r);
    }

    dialogo.oncancel = null;
    dialogo.close();
    const caixa = estado.sessao.registerId;
    gravarSessao(null);
    estado.ultimaEmissao = null;
    aviso(`Caixa ${caixa} fechado.`);
    mostrar('abertura');
}

function sessaoPerdida() {
    gravarSessao(null);
    aviso('Este caixa não está aberto no servidor da loja. Abra o caixa de novo.', 'erro');
    mostrar('abertura');
}

// --- generic question dialog -------------------------------------------------------

/**
 * Asks for a few fields in a modal and resolves with their values, or null when the
 * operator gives up (Esc). Fields: { id, rotulo, tipo: 'decimal', valor, opcoes: [] }.
 */
function perguntar({ titulo, texto = '', campos, ok = 'Confirmar', perigo = false, validar = () => null }) {
    const dialogo = $('pergunta');
    $('perg-titulo').textContent = titulo;
    $('perg-texto').textContent = texto;
    $('perg-erro').textContent = '';
    $('perg-ok').textContent = ok;
    $('perg-ok').className = perigo ? 'perigo' : 'primario';
    $('perg-campos').innerHTML = campos.map((c) => c.opcoes
        ? `<label>${escapar(c.rotulo)}<select data-id="${c.id}">${c.opcoes.map((o) => `<option>${escapar(o)}</option>`).join('')}</select></label>`
        : `<label>${escapar(c.rotulo)}<input data-id="${c.id}" value="${escapar(c.valor ?? '')}" ${c.tipo === 'decimal' ? 'inputmode="decimal"' : ''} /></label>`).join('');

    return new Promise((resolve) => {
        const terminar = (valor) => {
            $('form-pergunta').onsubmit = null;
            $('perg-cancelar').onclick = null;
            dialogo.oncancel = null;
            dialogo.close();
            resolve(valor);
        };
        $('form-pergunta').onsubmit = (e) => {
            e.preventDefault();
            const valores = {};
            for (const el of $('perg-campos').querySelectorAll('[data-id]')) valores[el.dataset.id] = el.value;
            const problema = validar(valores);
            if (problema) { $('perg-erro').textContent = problema; return; }
            terminar(valores);
        };
        $('perg-cancelar').onclick = () => terminar(null);
        dialogo.oncancel = (e) => { e.preventDefault(); terminar(null); };
        dialogo.showModal();
        const primeiro = $('perg-campos').querySelector('input, select');
        primeiro?.focus();
        primeiro?.select?.();
    });
}

// --- keyboard ----------------------------------------------------------------------

document.addEventListener('keydown', (e) => {
    // Function keys belong to the till: never reload the page or open the browser's search.
    if (/^F\d+$/.test(e.key)) e.preventDefault();

    if ($('pagamento').open) {
        if (e.key === 'F4') finalizar();
        if (e.altKey && /^[1-4]$/.test(e.key)) {
            e.preventDefault();
            document.querySelectorAll('input[name="meio"]')[Number(e.key) - 1].checked = true;
            $('pag-valor').focus();
            $('pag-valor').select();
        }
        return;
    }
    if ($('pergunta').open || $('fechamento').open) return;

    const tela = telaAtual();
    if (tela === 'recibo') {
        if (e.key === 'Enter') { e.preventDefault(); novaVenda(); }
        if (e.key === 'F5') window.print();
        return;
    }
    if (tela !== 'venda') return;

    if (!$('resultados').hidden) {
        if (e.key === 'ArrowDown') { e.preventDefault(); moverEscolha(1); return; }
        if (e.key === 'ArrowUp') { e.preventDefault(); moverEscolha(-1); return; }
        if (e.key === 'Escape') { e.preventDefault(); fecharResultados(); return; }
        if (e.key === 'Enter') {
            e.preventDefault();
            const produto = estado.resultados[estado.escolhido];
            if (produto) escolher(produto, estado.qtdPendente);
            return;
        }
    }

    switch (e.key) {
        case 'F2': $('entrada').focus(); if ($('entrada').value.trim()) lancar(); break;
        case 'F4': abrirPagamento(); break;
        case 'F6': cancelarVenda(); break;
        case 'F8': cancelarItem(); break;
        case 'F9': movimento(); break;
        case 'F10': fecharCaixa(); break;
        default: break;
    }
});

// --- wiring ------------------------------------------------------------------------

$('form-abertura').addEventListener('submit', abrirCaixa);
$('form-leitura').addEventListener('submit', lancar);
$('lista-resultados').addEventListener('click', (e) => {
    const li = e.target.closest('li[data-i]');
    if (li) escolher(estado.resultados[Number(li.dataset.i)], estado.qtdPendente);
});
document.querySelector('.atalhos').addEventListener('click', (e) => {
    const acao = e.target.closest('button')?.dataset.acao;
    ({
        buscar: () => { $('entrada').focus(); if ($('entrada').value.trim()) lancar(); },
        pagar: abrirPagamento,
        'cancelar-item': cancelarItem,
        'cancelar-venda': cancelarVenda,
        movimento,
        fechar: fecharCaixa,
    })[acao]?.();
});

$('pag-adicionar').addEventListener('click', adicionarPagamento);
$('pag-valor').addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); adicionarPagamento(); } });
$('pag-finalizar').addEventListener('click', finalizar);
$('pag-voltar').addEventListener('click', () => { $('pagamento').close(); $('entrada').focus(); });
$('pagamento').addEventListener('close', () => { if (telaAtual() === 'venda') $('entrada').focus(); });
$('pag-lista').addEventListener('click', (e) => {
    const i = e.target.closest('button[data-remover]')?.dataset.remover;
    if (i === undefined) return;
    estado.pagamento.tenders.splice(Number(i), 1);
    desenharPagamento();
});
document.querySelectorAll('input[name="meio"]').forEach((r) => r.addEventListener('change', () => { $('pag-valor').focus(); $('pag-valor').select(); }));

$('nova-venda').addEventListener('click', novaVenda);
$('imprimir').addEventListener('click', () => window.print());

// The Edge answers its health route even with the cloud down; silence means the store's own network.
setInterval(async () => {
    try { marcarEdge((await fetch('/health/live', { cache: 'no-store' })).ok); } catch { marcarEdge(false); }
}, 15000);

relogio();
setInterval(relogio, 30000);
mostrar(estado.sessao ? 'venda' : 'abertura');
if (estado.sessao) { novaVenda(); conferirSessao(); }
