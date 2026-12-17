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
    devolucao: null,      // { venda, returnId, chaves, approvedBy } - the sale being returned at the counter
    troca: null,          // { exchangeId, retorno, credito } - an exchange: the return waits for the new sale
    edgeNoAr: true,
    situacao: null,       // the Edge's /status: the store's level (ADR-0037)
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

/**
 * A quantity as the operator types it: "2", "1,250" or "1,25kg" in kilos, "350g" in grams
 * (turned into 0,350 kg). Returns the quantity in the product's unit, or null when it is not
 * a number. Grams of a unit product end up fractional and are refused by the caller.
 */
function lerQuantidade(texto) {
    const m = /^\s*(\d+(?:[.,]\d+)?)\s*(kg|g)?\s*$/i.exec(texto ?? '');
    if (!m) return null;
    const valor = lerDecimal(m[1]);
    if (valor == null) return null;
    return (m[2] ?? '').toLowerCase() === 'g' ? Math.round(valor) / 1000 : valor;
}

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
    else {
        localStorage.removeItem(SESSAO);
        localStorage.removeItem('rf.caixa.bloqueado'); // a closed till has nothing to lock
    }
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
        'operators.invalid': 'Matrícula ou PIN não conferem.',
        'operators.locked': 'PIN errado vezes demais: esta matrícula está travada por 5 minutos.',
        'operators.not_allowed': 'Esta pessoa não pode autorizar: precisa ser gerente.',
        'sales.duplicate_transaction': 'Esta venda já foi registrada.',
        'returns.sale_not_found': 'Venda não encontrada neste servidor. Confira a chave; compras de outra loja são devolvidas pela retaguarda.',
        'payments.capture_reversed': 'Esta cobrança no cartão ficou tempo demais sem venda e já foi estornada ao cliente. Passe o cartão de novo.',
        'payments.capture_used': 'Esta cobrança no cartão já pagou outra venda. Passe o cartão de novo.',
        'storage.full': 'O disco do servidor da loja está quase cheio: nenhuma venda ou cobrança nova até liberar espaço. Chame o suporte.',
        'returns.other_store': 'Este cupom é de outra loja (outro CNPJ). A devolução é feita na loja da compra ou pela retaguarda.',
        'returns.sale_not_completed': 'Esta venda não foi concluída; não há o que devolver.',
        'returns.window_closed': 'Passou o prazo de arrependimento. Defeito e garantia ainda podem ser devolvidos.',
        'returns.more_than_sold': 'Quantidade maior do que ainda pode voltar deste item.',
        'returns.self_approval': 'Quem autoriza não pode ser o operador.',
        'returns.no_open_session': 'O caixa não está aberto neste servidor. Abra o caixa de novo.',
        'returns.duplicate': 'Esta devolução já foi registrada.',
        'exchanges.credit_mismatch': 'O crédito da troca não confere com a devolução. Desista da troca (F6) e comece de novo.',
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
    $('bloquear').hidden = !s;
    $('contexto').innerHTML = s
        ? `Caixa <strong>${escapar(s.registerId)}</strong> · Operador <strong>${escapar(s.nome ?? s.operador)}</strong> · Dia ${s.businessDate.split('-').reverse().join('/')}`
        : 'Caixa fechado';

    const n = nivelDaLoja();
    const fila = estado.situacao?.outbox.pending ?? 0;
    const chips = [`<button type="button" class="chip ${n.tom}" data-nivel title="O que funciona agora">${escapar(n.curto)}</button>`];
    if (n.nivel > 0 && n.nivel < 3 && fila > 0) chips.push(`<span class="chip neutro">${fila} ${fila === 1 ? 'envio' : 'envios'} na fila</span>`);
    if (n.nivel === 0 && estado.ultimaEmissao === 'contingency') chips.push('<span class="chip atencao">Última NFC-e em contingência</span>');
    $('situacao').innerHTML = chips.join('');
}

const hora = (iso) => (iso ? new Date(iso).toLocaleTimeString('pt-BR', { hour: '2-digit', minute: '2-digit' }) : null);
const quando = (iso) => {
    if (!iso) return null;
    const d = new Date(iso);
    return d.toDateString() === new Date().toDateString() ? `às ${hora(iso)}` : `em ${d.toLocaleDateString('pt-BR')} às ${hora(iso)}`;
};

/**
 * The store's level (ADR-0037) in the operator's words: what still works, and what not to
 * promise the customer. Level 3 is this screen's own conclusion: the Edge did not answer.
 */
function nivelDaLoja() {
    const s = estado.situacao;
    if (!estado.edgeNoAr) {
        return {
            nivel: 3, tom: 'urgente', curto: 'Servidor da loja fora', titulo: 'Nível 3 · o servidor da loja não responde',
            funciona: [],
            perde: ['Nada pode ser vendido por este caixa enquanto o servidor da loja não responder.'],
            fazer: 'Confira o cabo de rede do caixa. Se outros caixas também pararam, chame o suporte e siga o procedimento manual de venda.',
        };
    }
    if (!s) return { nivel: 0, tom: '', curto: 'Conferindo a loja…', titulo: 'Conferindo a situação da loja', funciona: [], perde: [], fazer: '' };

    const semNuvem = s.conditions.includes('cloud_unreachable');
    const contingencia = s.conditions.includes('sefaz_contingency');
    const discoBaixo = s.conditions.includes('disk_low');
    const discoCheio = s.conditions.includes('disk_full');
    const funciona = ['Venda, pagamento em dinheiro, cartão e Pix', 'Abertura, sangria, suprimento e fechamento do caixa', 'Devolução e troca de compras feitas nesta loja'];
    const perde = [];
    if (contingencia) {
        funciona.push('NFC-e emitida em contingência: a nota vale e é transmitida sozinha quando a SEFAZ voltar');
        perde.push('Consulta da nota pelo cliente no site da SEFAZ só depois da transmissão');
    } else {
        funciona.push('NFC-e autorizada na hora pela SEFAZ');
    }
    if (semNuvem) {
        const desde = quando(s.cloud.lastContact);
        perde.push(`Preço e promoções novas do ERP: os preços estão congelados ${desde ? `desde o último contato, ${desde}` : 'na última versão que chegou à loja'}`);
        perde.push('Identificar cliente que ainda não comprou nesta loja (o CPF na nota continua valendo)');
    }

    const fila = s.outbox.pending;
    const espera = fila > 0
        ? `${fila} ${fila === 1 ? 'registro aguarda' : 'registros aguardam'} envio à nuvem${s.outbox.oldestAt ? ` desde ${hora(s.outbox.oldestAt)}` : ''}; ${semNuvem ? 'sobem sozinhos quando ela voltar' : 'subindo agora'}.`
        : 'Nada pendente de envio à nuvem.';

    if (discoCheio) {
        return { nivel: 3, tom: 'urgente', curto: 'Disco da loja cheio · venda parada', titulo: 'Disco do servidor da loja quase cheio',
            funciona: ['Consultas, fechamento do caixa e envio do que já foi vendido'],
            perde: ['Venda e cobrança novas: recusadas antes de começar, para nenhuma ficar pela metade'],
            fazer: 'Chame o suporte para liberar espaço no servidor da loja. Nenhuma venda registrada se perdeu.' };
    }
    if (s.conditions.includes('clock_skew')) {
        const min = Math.round(Math.abs(s.cloud.clockOffsetSeconds ?? 0) / 60);
        perde.push(`Aviso: o relógio do servidor da loja está ${min} min ${(s.cloud.clockOffsetSeconds ?? 0) > 0 ? 'atrasado' : 'adiantado'}. Preço com vigência e NFC-e dependem dele: chame o suporte para acertar a hora.`);
    }
    if (discoBaixo) perde.push('Aviso: o disco do servidor da loja está acabando. A venda segue normal; chame o suporte antes que pare.');

    if (contingencia) {
        return { nivel: 2, tom: 'atencao', curto: semNuvem ? 'SEFAZ e nuvem fora · vendendo' : 'SEFAZ fora · NFC-e em contingência',
            titulo: `Nível 2 · SEFAZ fora${semNuvem ? ' e nuvem inalcançável' : ''}`, funciona, perde, fazer: espera };
    }
    if (semNuvem) {
        return { nivel: 1, tom: 'atencao', curto: 'Sem nuvem · venda normal', titulo: 'Nível 1 · nuvem inalcançável', funciona, perde, fazer: espera };
    }
    if (s.cloud.state === 'unknown') {
        return { nivel: 0, tom: '', curto: 'Loja no ar · conferindo a nuvem', titulo: 'Conferindo a nuvem', funciona, perde, fazer: espera };
    }
    if (s.conditions.includes('clock_skew')) {
        return { nivel: 0, tom: 'atencao', curto: 'Relógio da loja errado', titulo: 'Nível 0 · relógio do servidor desajustado', funciona, perde, fazer: espera };
    }
    if (discoBaixo) {
        return { nivel: 0, tom: 'atencao', curto: 'Disco da loja acabando', titulo: 'Nível 0 · disco do servidor acabando', funciona, perde, fazer: espera };
    }
    return { nivel: 0, tom: 'ok', curto: 'Tudo no ar', titulo: 'Nível 0 · tudo no ar', funciona, perde, fazer: espera };
}

function mostrarNivel() {
    const n = nivelDaLoja();
    $('nivel-titulo').textContent = n.titulo;
    const lista = (itens) => itens.map((t) => `<li>${escapar(t)}</li>`).join('');
    $('nivel-corpo').innerHTML =
        (n.funciona.length ? `<h3>Funciona</h3><ul class="nivel-ok">${lista(n.funciona)}</ul>` : '') +
        (n.perde.length ? `<h3>Não prometa ao cliente</h3><ul class="nivel-perde">${lista(n.perde)}</ul>` : '') +
        (n.fazer ? `<p class="suave">${escapar(n.fazer)}</p>` : '');
    $('nivel').showModal();
    $('nivel-fechar').focus();
}

/** Polls the Edge's level; a route that does not answer is level 3. */
async function atualizarSituacao() {
    try {
        const r = await fetch(`${API}/status`, { cache: 'no-store' });
        if (!r.ok) throw new Error(String(r.status));
        estado.situacao = await r.json();
        estado.edgeNoAr = true;
    } catch {
        estado.edgeNoAr = false;
    }
    desenharTopo();
    if ($('nivel').open) mostrarNivel();
}

function marcarEdge(noAr) {
    if (estado.edgeNoAr === noAr) return;
    estado.edgeNoAr = noAr;
    desenharTopo();
    if (noAr) atualizarSituacao();
}

function relogio() {
    $('relogio').textContent = new Date().toLocaleTimeString('pt-BR', { hour: '2-digit', minute: '2-digit' });
}

// --- opening -----------------------------------------------------------------------

async function abrirCaixa(ev) {
    ev.preventDefault();
    const registerId = $('ab-caixa').value.trim().toUpperCase();
    const operador = $('ab-operador').value.trim();
    const pin = $('ab-pin').value.trim();
    const fundo = lerDecimal($('ab-fundo').value);
    if (!registerId || !operador || fundo === null || fundo < 0) {
        aviso('Preencha caixa, operador e o fundo de troco (pode ser 0).', 'erro');
        return;
    }

    const pessoa = await conferirPessoa(operador, pin);
    if (pessoa.erro) {
        aviso(pessoa.erro, 'erro');
        $('ab-pin').value = '';
        $('ab-pin').focus();
        return;
    }

    const sessao = { sessionId: novoId(), registerId, operador, nome: pessoa.nome, operatorId: pessoa.operatorId, businessDate: hoje() };
    const r = await api('POST', '/cash-sessions', {
        sessionId: sessao.sessionId, registerId, operatorId: sessao.operatorId, businessDate: sessao.businessDate, openingFloat: centavos(fundo), pin,
    });
    if (!r.ok) {
        if (r.problem?.title === 'cashier.register_busy') await retomar(registerId, operador, pessoa);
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
async function retomar(registerId, operador, pessoa) {
    const r = await api('GET', `/registers/${encodeURIComponent(registerId)}/session`);
    if (!r.ok) {
        aviso(explicar(r), 'erro');
        return;
    }

    if (r.data.operatorId !== pessoa.operatorId) {
        aviso(`O caixa ${registerId} está aberto por outro operador. Ele precisa fechar o caixa antes.`, 'erro');
        return;
    }

    localStorage.setItem('rf.caixa.ultimo', registerId);
    gravarSessao({ sessionId: r.data.sessionId, registerId, operador, nome: pessoa.nome, operatorId: r.data.operatorId, businessDate: r.data.businessDate });
    $('form-abertura').reset();
    aviso(r.data.status === 'closing'
        ? `Caixa ${registerId} retomado. O fechamento já tinha começado: termine com F10.`
        : `Caixa ${registerId} retomado - ele já estava aberto.`);
    novaVenda();
}

/**
 * Matrícula and PIN checked by the store's server against the roster (ADR-0038). A store
 * that never received a roster answers no_roster, and the till goes on by matrícula alone.
 */
async function conferirPessoa(matricula, pin, papel = null) {
    const r = await api('POST', '/operators/verify', { matricula: matricula.trim(), pin: pin.trim(), role: papel });
    if (r.ok) return { operatorId: r.data.operatorId, nome: r.data.name, pin: pin.trim() };
    if (r.problem?.title === 'operators.no_roster') return { operatorId: idDaMatricula(matricula), nome: null, pin: null, semLista: true };
    return { erro: explicar(r) };
}

// --- screen lock (ADR-0038) ------------------------------------------------------------

const BLOQUEIO = 'rf.caixa.bloqueado';
const INATIVIDADE_MS = 5 * 60 * 1000;
let ultimoUso = Date.now();

function bloquear() {
    if (!estado.sessao || $('bloqueio').open) return;
    localStorage.setItem(BLOQUEIO, '1');
    const s = estado.sessao;
    $('bloq-texto').textContent = `Caixa ${s.registerId} · operador ${s.nome ?? s.operador}. Digite o PIN para continuar; um gerente também pode destravar.`;
    $('bloq-matricula').value = s.operador;
    $('bloq-pin').value = '';
    $('bloq-erro').textContent = '';
    $('bloqueio').showModal();
    $('bloq-pin').focus();
}

async function destravar(ev) {
    ev.preventDefault();
    const s = estado.sessao;
    const matricula = $('bloq-matricula').value.trim();
    const proprio = matricula === s.operador;
    const pessoa = await conferirPessoa(matricula, $('bloq-pin').value, proprio ? null : 'manager');
    if (pessoa.erro || (pessoa.semLista && !proprio)) {
        $('bloq-erro').textContent = pessoa.erro ?? 'Sem a lista de operadores, só o próprio operador destrava.';
        $('bloq-pin').value = '';
        $('bloq-pin').focus();
        return;
    }
    // A till opened before the store had its roster carries the matrícula-only id: same person, still theirs.
    if (proprio && !pessoa.semLista && pessoa.operatorId !== s.operatorId && s.operatorId !== idDaMatricula(matricula)) {
        $('bloq-erro').textContent = 'Esta matrícula não é a de quem abriu o caixa.';
        return;
    }

    localStorage.removeItem(BLOQUEIO);
    ultimoUso = Date.now();
    $('bloqueio').close();
    if (telaAtual() === 'venda') $('entrada').focus();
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
    estado.troca = null;
    desenharTroca();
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

    const m = /^(\d+(?:[.,]\d+)?\s*(?:kg|g)?)\s*\*\s*(.+)$/i.exec(texto);
    const quantidade = m ? lerQuantidade(m[1]) : null;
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
    if (qtd != null && produto.unit !== 'KG' && !Number.isInteger(qtd)) {
        aviso(`${produto.description} é vendido por unidade: a quantidade não pode ser fracionada nem em gramas.`, 'erro');
        return;
    }
    if (qtd == null && produto.unit === 'KG') {
        const resposta = await perguntar({
            titulo: `Peso de ${produto.description}`,
            texto: 'Leia o peso na balança: em quilos (1,250) ou em gramas (350g).',
            campos: [{ id: 'peso', rotulo: 'Peso (kg, ou g com o sufixo)' }],
            validar: (v) => (lerQuantidade(v.peso) > 0 ? null : 'Informe o peso: 1,250 (em kg) ou 350g.'),
        });
        if (!resposta) return;
        qtd = lerQuantidade(resposta.peso);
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
    estado.cancelamentos.push({ item: n, product: removido.product, quantity: removido.quantity, motivo: r.motivo });
    await cotar();
    aviso(`Item ${n} cancelado: ${r.motivo}.`);
    $('entrada').focus();
}

async function cancelarVenda() {
    if (!estado.itens.length && !estado.troca) return;
    if (estado.pagamento?.tenders.some((t) => CARTAO.has(t.method))) {
        aviso('Há cartão ou Pix aprovado nesta venda: o estorno pelo TEF ainda não está disponível no caixa. Finalize a venda e faça a devolução.', 'erro');
        return;
    }

    const r = await perguntar({
        titulo: 'Cancelar a venda inteira?',
        texto: estado.troca
            ? 'Desiste da troca: nada foi devolvido nem vendido, e os produtos podem voltar depois.'
            : `${estado.itens.length} itens, ${moeda.format(estado.cotacao?.total ?? 0)}. Nada foi emitido ainda.`,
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

    if (estado.troca && totalVenda() < estado.troca.credito) {
        aviso(`Na troca, os produtos novos precisam somar ao menos o crédito (${moeda.format(estado.troca.credito)}). Lance mais itens, ou desista com F6 e faça a devolução do dinheiro.`, 'erro');
        return;
    }

    estado.pagamento ??= { saleId: novoId(), tenders: estado.troca ? [{ method: 'store_credit', amount: estado.troca.credito }] : [] };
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
            <span>${moeda.format(t.amount)} ${CARTAO.has(t.method) || t.method === 'store_credit' ? '' : `<button type="button" data-remover="${i}">remover</button>`}</span>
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
        voids: estado.cancelamentos.map((c) => ({ product: c.product, quantity: c.quantity, reason: c.motivo })),
    };
    const r = estado.troca
        ? await api('POST', '/exchanges', { exchangeId: estado.troca.exchangeId, return: estado.troca.retorno, sale: corpo })
        : await api('POST', '/sales', corpo);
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
    mostrarRecibo(estado.troca ? r.data.sale : r.data, corpo);
}

// --- receipt -----------------------------------------------------------------------

function mostrarRecibo(venda, corpo) {
    estado.ultimaEmissao = venda.emission;
    estado.ultimaVenda = venda.saleId;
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
        `<img class="qrcode" alt="QR Code da NFC-e" src="${API}/sales/${encodeURIComponent(venda.saleId)}/qrcode.svg">` +
        (corpo.consumerCpf ? `CONSUMIDOR CPF ${corpo.consumerCpf.replace(/(\d{3})(\d{3})(\d{3})(\d{2})/, '$1.$2.$3-$4')}\n` : 'CONSUMIDOR NÃO IDENTIFICADO\n') +
        (venda.protocol ? `Protocolo de autorização ${escapar(venda.protocol)}\n` : '') +
        `<hr><span class="centro">Venda ${escapar(venda.transactionKey)}</span>` +
        (estado.troca ? `<span class="centro">Troca · crédito de devolução ${moeda.format(estado.troca.credito)}</span>` : '');

    $('aviso-contingencia').innerHTML = '<strong>Venda emitida em contingência</strong><span>A SEFAZ não respondeu a tempo. A NFC-e foi assinada aqui e será transmitida sozinha quando ela voltar — a venda vale normalmente.</span>';
    $('aviso-contingencia').hidden = !contingencia;
    $('troco-final').innerHTML = venda.change > 0
        ? `<span>Troco</span><strong>${moeda.format(venda.change)}</strong>`
        : `<span>Total pago</span><strong>${moeda.format(venda.total)}</strong>`;
    mostrar('recibo');
    // The store's printer prints on its own and opens the drawer when cash came in;
    // without one, the operator prints from the browser (F5).
    imprimirCupom({ automatico: true, gaveta: corpo.payments.some((t) => t.method === 'cash') });
}

async function imprimirCupom({ automatico = false, gaveta = false } = {}) {
    if (!estado.ultimaVenda) return;
    const r = await api('POST', `/sales/${encodeURIComponent(estado.ultimaVenda)}/print?drawer=${gaveta}`);
    if (r.ok) {
        if (!automatico) aviso('Cupom enviado para a impressora.');
        return;
    }
    if (r.problem?.title === 'printer.not_configured') {
        if (!automatico) window.print();
        return;
    }
    aviso(`A impressora não respondeu: confira papel, tampa e cabo. ${automatico ? 'Pode reimprimir com F5.' : ''}`, 'erro');
}

// --- returns and exchanges -------------------------------------------------------

const MOTIVOS = { regret: 'Arrependimento', defect: 'Defeito', divergence: 'Divergência', warranty: 'Garantia' };

function abrirDevolucao() {
    if (estado.troca) { aviso('Já há uma troca em andamento. Termine-a ou desista com F6.', 'erro'); return; }
    if (estado.itens.length) { aviso('Termine ou cancele a venda atual antes da devolução.', 'erro'); return; }
    estado.devolucao = null;
    $('dev-cupom').value = '';
    $('dev-venda').hidden = true;
    $('dev-erro').textContent = '';
    $('dev-devolver').disabled = true;
    $('dev-trocar').disabled = true;
    $('devolucao').showModal();
    $('dev-cupom').focus();
}

async function buscarVendaParaDevolver() {
    const q = $('dev-cupom').value.trim();
    if (!q) { $('dev-erro').textContent = 'Leia o QR Code ou digite a chave de acesso / número da venda.'; return; }
    $('dev-erro').textContent = 'Procurando a venda…';
    const r = await api('GET', `/sales/lookup?q=${encodeURIComponent(q)}`);
    if (!r.ok) { $('dev-erro').textContent = explicar(r); return; }

    const venda = r.data;
    estado.devolucao = { venda, returnId: novoId(), chaves: {}, approvedBy: null };
    const data = new Date(venda.completedAt ?? venda.businessDate).toLocaleDateString('pt-BR');
    const pagos = venda.payments.map((p) => `${MEIOS[p.method] ?? p.method} ${moeda.format(p.amount)}`).join(' + ');
    $('dev-resumo').textContent = `Venda ${venda.register} nº ${venda.sequence} de ${data} · ${moeda.format(venda.total)} pagos em ${pagos}. ` +
        `Arrependimento até ${venda.regretWindowDays} dias; acima de ${moeda.format(venda.approvalLimit)} o gerente autoriza.`;
    $('dev-linhas').innerHTML = venda.lines.map((l) => `
        <tr class="${l.returnable > 0 ? '' : 'esgotado'}">
            <td class="n">${l.number}</td>
            <td>${escapar(l.description)} <span class="codigo">${escapar(l.product)}</span></td>
            <td class="num">${numero.format(l.quantity)} ${escapar(l.unit)}</td>
            <td class="num">${l.returnable > 0 ? numero.format(l.returnable) : 'já devolvido'}</td>
            <td class="num"><input data-linha="${l.number}" inputmode="decimal" value="" placeholder="${l.unit === 'KG' ? 'kg ou 350g' : '0'}" ${l.returnable > 0 ? '' : 'disabled'} /></td>
            <td><select data-motivo="${l.number}" ${l.returnable > 0 ? '' : 'disabled'}>${Object.entries(MOTIVOS).map(([v, t]) => `<option value="${v}">${t}</option>`).join('')}</select></td>
        </tr>`).join('');
    $('dev-cidade').value ||= venda.store.city;
    $('dev-ibge').value ||= String(venda.store.cityCode);
    $('dev-uf').value ||= venda.store.state;
    $('dev-venda').hidden = false;
    $('dev-erro').textContent = '';
    $('dev-devolver').disabled = false;
    $('dev-trocar').disabled = false;
    $('dev-linhas').querySelector('input:not([disabled])')?.focus();
}

/** The return as the Edge takes it, or a message saying what is missing. */
function pedidoDeDevolucao() {
    const d = estado.devolucao;
    const itens = [];
    for (const l of d.venda.lines) {
        const campo = $('dev-linhas').querySelector(`[data-linha="${l.number}"]`);
        const qtd = lerQuantidade(campo.value);
        if (campo.value.trim() === '' || qtd === 0) continue;
        if (!(qtd > 0) || qtd > l.returnable) return { erro: `Item ${l.number}: devolva de 0 a ${numero.format(l.returnable)}.` };
        itens.push({ saleLine: l.number, quantity: qtd, reason: $('dev-linhas').querySelector(`[data-motivo="${l.number}"]`).value });
    }
    if (!itens.length) return { erro: 'Informe a quantidade a devolver de ao menos um item.' };

    const so = (id) => $(id).value.replace(/\D/g, '');
    const texto = (id) => $(id).value.trim();
    const consumer = {
        cpf: so('dev-cpf'), name: texto('dev-nome'), street: texto('dev-rua'), number: texto('dev-numero'), district: texto('dev-bairro'),
        cityCode: Number(so('dev-ibge')), city: texto('dev-cidade'), state: texto('dev-uf').toUpperCase(), zipCode: so('dev-cep'),
    };
    if (consumer.cpf.length !== 11) return { erro: 'A NF-e de devolução identifica o consumidor: informe o CPF (11 dígitos).' };
    if (!consumer.name || !consumer.street || !consumer.number || !consumer.district || !consumer.city) return { erro: 'Preencha nome e endereço completo do consumidor.' };
    if (consumer.zipCode.length !== 8) return { erro: 'O CEP tem 8 dígitos.' };
    if (String(consumer.cityCode).length !== 7) return { erro: 'O código IBGE da cidade tem 7 dígitos.' };
    if (consumer.state.length !== 2) return { erro: 'Informe a UF com 2 letras.' };

    return {
        pedido: {
            returnId: d.returnId, saleId: d.venda.saleId, registerId: estado.sessao.registerId,
            items: itens, approvedBy: d.approvedBy, approverPin: d.approverPin ?? null, consumer,
        },
    };
}

/** The Edge's preview of the return, asking for the manager when the amount needs one. */
async function preverDevolucao() {
    const montado = pedidoDeDevolucao();
    if (montado.erro) { $('dev-erro').textContent = montado.erro; return null; }

    $('dev-erro').textContent = 'Conferindo a devolução…';
    let r = await api('POST', '/returns/preview', montado.pedido);
    if (!r.ok && r.problem?.title === 'returns.approval_required') {
        $('dev-erro').textContent = '';
        const autoriza = await perguntar({
            titulo: 'Autorização do gerente',
            texto: `Devoluções acima de ${moeda.format(estado.devolucao.venda.approvalLimit)} precisam de outra pessoa autorizando.`,
            campos: [{ id: 'matricula', rotulo: 'Matrícula do gerente', tipo: 'decimal' }, { id: 'pin', rotulo: 'PIN do gerente', tipo: 'pin' }],
            validar: (v) => !v.matricula.trim() ? 'Informe a matrícula.' : v.matricula.trim() === estado.sessao.operador ? 'O gerente não pode ser o próprio operador.' : null,
        });
        if (!autoriza) { $('dev-erro').textContent = 'Devolução não autorizada.'; return null; }
        const gerente = await conferirPessoa(autoriza.matricula, autoriza.pin, 'manager');
        if (gerente.erro) { $('dev-erro').textContent = gerente.erro; return null; }
        estado.devolucao.approvedBy = gerente.operatorId;
        estado.devolucao.approverPin = gerente.pin;
        montado.pedido.approvedBy = estado.devolucao.approvedBy;
        montado.pedido.approverPin = estado.devolucao.approverPin;
        r = await api('POST', '/returns/preview', montado.pedido);
    }
    if (!r.ok) { $('dev-erro').textContent = explicar(r); return null; }
    $('dev-erro').textContent = '';
    return { pedido: montado.pedido, previa: r.data };
}

async function devolverDinheiro() {
    const conferida = await preverDevolucao();
    if (!conferida) return;
    const { pedido, previa } = conferida;

    const plano = previa.refunds.map((s) => `${MEIOS[s.method] ?? s.method}: ${moeda.format(s.amount)}${s.needsAcquirer ? ' (estorno no cartão/Pix)' : s.method === 'cash' ? ' (sai da gaveta)' : ''}`).join(' · ');
    const ok = await perguntar({ titulo: `Devolver ${moeda.format(previa.total)}?`, texto: `O dinheiro volta pelos meios da compra: ${plano}.`, campos: [], ok: 'Devolver' });
    if (!ok) return;

    $('dev-devolver').disabled = true;
    const refunds = [];
    for (const s of previa.refunds.filter((x) => x.needsAcquirer)) {
        $('dev-erro').textContent = `Estornando ${moeda.format(s.amount)} no ${MEIOS[s.method]}…`;
        const chave = (estado.devolucao.chaves[`${s.paymentIndex}:${s.amount}`] ??= novoId());
        const r = await api('POST', '/tef/refund', { key: chave, saleId: pedido.saleId, paymentIndex: s.paymentIndex, amount: s.amount });
        refunds.push(r.ok
            ? { paymentIndex: s.paymentIndex, confirmed: true, acquirerNsu: r.data.acquirerNsu, tefTransactionId: r.data.concentratorTransactionId, authorizationCode: r.data.authorizationCode }
            : { paymentIndex: s.paymentIndex, confirmed: false });
    }

    $('dev-erro').textContent = 'Registrando a devolução…';
    const r = await api('POST', '/returns', { ...pedido, refunds });
    $('dev-devolver').disabled = false;
    if (!r.ok) {
        $('dev-erro').textContent = r.status === 0 ? `${explicar(r)} Pode tentar de novo: a devolução não será duplicada.` : explicar(r);
        if (r.problem?.title === 'cashier.session_not_found') sessaoPerdida();
        return;
    }

    $('devolucao').close();
    mostrarComprovanteDevolucao(r.data, previa);
}

async function iniciarTroca() {
    const conferida = await preverDevolucao();
    if (!conferida) return;
    $('devolucao').close();
    novaVenda();
    estado.troca = { exchangeId: novoId(), retorno: conferida.pedido, credito: conferida.previa.total };
    desenharTroca();
    aviso(`Troca iniciada: ${moeda.format(conferida.previa.total)} de crédito. Lance os produtos novos.`);
}

function desenharTroca() {
    $('troca-ativa').hidden = !estado.troca;
    if (estado.troca) $('troca-credito').textContent = moeda.format(estado.troca.credito);
}

function mostrarComprovanteDevolucao(devolucao, previa) {
    const venda = estado.devolucao.venda;
    const porLinha = new Map(venda.lines.map((l) => [l.number, l]));
    const itens = previa.items.map((i) => {
        const l = porLinha.get(i.saleLine);
        return `${String(i.saleLine).padStart(3, '0')} ${escapar(l?.description ?? i.product)}\n    ${numero.format(i.quantity)} ${escapar(l?.unit ?? '')}${moeda.format(i.refund).padStart(24)}`;
    }).join('\n');
    const pendentes = devolucao.refunds.filter((x) => x.status !== 'refunded');
    const meios = devolucao.refunds.map((x) =>
        `${(MEIOS[x.method] ?? x.method).padEnd(18)}${moeda.format(x.amount).padStart(14)}${x.status === 'refunded' ? '' : '\n    ESTORNO PENDENTE'}`).join('\n');

    $('cupom').innerHTML =
        `<span class="centro forte">RETAILFLOW · LOJA</span>` +
        `<span class="centro forte">COMPROVANTE DE DEVOLUÇÃO</span>` +
        `<span class="centro">Venda ${escapar(venda.register)} nº ${venda.sequence}</span><hr>` +
        `${itens}<hr>` +
        `<span class="forte">TOTAL DEVOLVIDO${moeda.format(devolucao.total).padStart(18)}</span>\n${meios}<hr>` +
        `A NF-e de devolução é emitida pela\nretaguarda em nome do consumidor.\n` +
        `<hr><span class="centro">Devolução ${escapar(devolucao.returnId.slice(0, 8).toUpperCase())}</span>`;

    $('aviso-contingencia').hidden = pendentes.length === 0;
    $('aviso-contingencia').innerHTML = `<strong>Estorno pendente</strong><span>A operadora não confirmou o estorno de ${moeda.format(pendentes.reduce((s, x) => s + x.amount, 0))}. ` +
        'A devolução está registrada e o valor fica devido ao cliente; a retaguarda conclui o estorno.</span>';
    const dinheiro = devolucao.refunds.filter((x) => x.method === 'cash').reduce((s, x) => s + x.amount, 0);
    $('troco-final').innerHTML = dinheiro > 0
        ? `<span>Entregar em dinheiro</span><strong>${moeda.format(dinheiro)}</strong>`
        : `<span>Total devolvido</span><strong>${moeda.format(devolucao.total)}</strong>`;
    estado.devolucao = null;
    mostrar('recibo');
    // The store's printer prints on its own and opens the drawer when cash came in;
    // without one, the operator prints from the browser (F5).
    imprimirCupom({ automatico: true, gaveta: corpo.payments.some((t) => t.method === 'cash') });
}

async function imprimirCupom({ automatico = false, gaveta = false } = {}) {
    if (!estado.ultimaVenda) return;
    const r = await api('POST', `/sales/${encodeURIComponent(estado.ultimaVenda)}/print?drawer=${gaveta}`);
    if (r.ok) {
        if (!automatico) aviso('Cupom enviado para a impressora.');
        return;
    }
    if (r.problem?.title === 'printer.not_configured') {
        if (!automatico) window.print();
        return;
    }
    aviso(`A impressora não respondeu: confira papel, tampa e cabo. ${automatico ? 'Pode reimprimir com F5.' : ''}`, 'erro');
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
            { id: 'pin', rotulo: 'PIN de quem autoriza', tipo: 'pin' },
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
    const autoriza = await conferirPessoa(r.autoriza, r.pin, 'manager');
    if (autoriza.erro) {
        aviso(autoriza.erro, 'erro');
        return;
    }
    const resposta = await api('POST', `/cash-sessions/${estado.sessao.sessionId}/movements`, {
        kind: sangria ? 'withdrawal' : 'supply',
        amount: centavos(lerDecimal(r.valor)),
        reason: r.motivo.trim(),
        authorizedBy: autoriza.operatorId,
        authorizerPin: autoriza.pin,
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
        : `<label>${escapar(c.rotulo)}<input data-id="${c.id}" value="${escapar(c.valor ?? '')}" ${c.tipo === 'decimal' ? 'inputmode="decimal"' : ''}${c.tipo === 'pin' ? ' type="password" inputmode="numeric" maxlength="8" autocomplete="off"' : ''} /></label>`).join('');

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
        const primeiro = $('perg-campos').querySelector('input, select') ?? $('perg-ok');
        primeiro?.focus();
        primeiro?.select?.();
    });
}

// --- keyboard ----------------------------------------------------------------------

document.addEventListener('keydown', (e) => {
    // Function keys belong to the till: never reload the page or open the browser's search.
    if (/^F\d+$/.test(e.key)) e.preventDefault();
    if ($('bloqueio').open) return;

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
    if ($('devolucao').open) {
        if (e.key === 'Enter' && document.activeElement === $('dev-cupom')) { e.preventDefault(); buscarVendaParaDevolver(); }
        return;
    }
    if ($('pergunta').open || $('fechamento').open || $('nivel').open) return;

    const tela = telaAtual();
    if (tela === 'recibo') {
        if (e.key === 'Enter') { e.preventDefault(); novaVenda(); }
        if (e.key === 'F5') { e.preventDefault(); imprimirCupom(); }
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
        case 'F7': abrirDevolucao(); break;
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
        devolucao: abrirDevolucao,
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

$('dev-buscar').addEventListener('click', buscarVendaParaDevolver);
$('dev-devolver').addEventListener('click', devolverDinheiro);
$('dev-trocar').addEventListener('click', iniciarTroca);
$('dev-cancelar').addEventListener('click', () => $('devolucao').close());
$('devolucao').addEventListener('close', () => { if (telaAtual() === 'venda') $('entrada').focus(); });

$('nova-venda').addEventListener('click', novaVenda);
$('imprimir').addEventListener('click', () => imprimirCupom());

// The Edge answers its status with the cloud down too; silence means the store's own network.
setInterval(atualizarSituacao, 10000);
atualizarSituacao();
$('situacao').addEventListener('click', (e) => { if (e.target.closest('[data-nivel]')) mostrarNivel(); });
$('nivel-fechar').addEventListener('click', () => $('nivel').close());

relogio();
setInterval(relogio, 30000);
mostrar(estado.sessao ? 'venda' : 'abertura');
if (estado.sessao) { novaVenda(); conferirSessao(); }

// Idle for five minutes with a till open: the screen locks (ADR-0038). A reload does not unlock it.
for (const evento of ['keydown', 'pointerdown', 'wheel']) document.addEventListener(evento, () => { ultimoUso = Date.now(); }, { capture: true, passive: true });
setInterval(() => { if (estado.sessao && Date.now() - ultimoUso > INATIVIDADE_MS) bloquear(); }, 15000);
$('form-bloqueio').addEventListener('submit', destravar);
$('bloqueio').addEventListener('cancel', (e) => e.preventDefault());
$('bloquear').addEventListener('click', bloquear);
if (estado.sessao && localStorage.getItem(BLOQUEIO)) bloquear();
