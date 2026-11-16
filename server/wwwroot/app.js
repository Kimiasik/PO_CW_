'use strict';

const STAGES = ['query_expansion', 'keyword_search', 'done'];
const $ = (id) => document.getElementById(id);

let socket = null;
let pending = null; // { query, startedAt, terms }

// ---------- status bar ----------

function setPill(id, text, cls) {
  const el = $(id);
  el.textContent = text;
  el.className = 'pill ' + (cls || '');
}

async function refreshStatus() {
  try {
    const health = await (await fetch('/api/health')).json();
    setPill('pill-server', 'сервер: ok', 'ok');
    setPill('pill-ollama', health.ollama ? 'LLM: доступна' : 'LLM: недоступна', health.ollama ? 'ok' : 'warn');
  } catch {
    setPill('pill-server', 'сервер: недоступний', 'err');
  }
  try {
    const stats = await (await fetch('/api/stats')).json();
    const text = stats.documents > 0
      ? `індекс: ${stats.documents.toLocaleString('uk-UA')} док., ${stats.threads_used} пот., ${stats.index_build_time_ms} мс`
      : `індекс: ${stats.state === 'building' ? 'будується…' : 'порожній'}`;
    setPill('pill-index', text, stats.documents > 0 ? 'ok' : 'warn');
  } catch {
    setPill('pill-index', 'індекс: ?', 'err');
  }
}

// ---------- pipeline visualisation ----------

function resetPipeline() {
  for (const s of STAGES) {
    document.querySelector(`[data-stage="${s}"]`).className = 'stage';
    $('meta-' + s).textContent = 'очікування';
  }
  $('terms').hidden = true;
  $('message').hidden = true;
  $('results').replaceChildren();
}

function markStage(stage, state, meta) {
  const el = document.querySelector(`[data-stage="${stage}"]`);
  if (!el) return;
  el.className = 'stage ' + state;
  if (meta !== undefined) $('meta-' + stage).textContent = meta;
}

function showMessage(text, isError) {
  const el = $('message');
  el.textContent = text;
  el.className = 'message' + (isError ? ' err' : '');
  el.hidden = false;
}

// ---------- WebSocket ----------

function openSocket() {
  return new Promise((resolve, reject) => {
    if (socket && socket.readyState === WebSocket.OPEN) {
      resolve(socket);
      return;
    }
    const proto = location.protocol === 'https:' ? 'wss' : 'ws';
    const ws = new WebSocket(`${proto}://${location.host}/ws/search`);
    ws.onopen = () => { socket = ws; resolve(ws); };
    ws.onerror = () => reject(new Error('не вдалося підключитися до /ws/search'));
    ws.onclose = () => {
      if (socket === ws) socket = null;
      if (pending) {
        showMessage('З’єднання закрито до завершення пайплайну', true);
        finish();
      }
    };
    ws.onmessage = (event) => {
      if (ws !== socket) return; // ignore events of an old socket
      let msg;
      try {
        msg = JSON.parse(event.data);
      } catch {
        showMessage('Некоректна відповідь сервера', true);
        return;
      }
      handleStage(msg);
    };
  });
}

function handleStage(msg) {
  if (!pending) return;
  const data = msg.data || {};
  switch (msg.stage) {
    case 'query_expansion': {
      const meta = data.llm_used
        ? `${data.time_ms} мс · +${data.expanded_terms.length} термів`
        : `без LLM (${data.fallback_reason || 'вимкнено'})`;
      markStage('query_expansion', 'done', meta);
      markStage('keyword_search', 'active', 'виконується…');
      pending.terms = [...(data.original_terms || []), ...(data.expanded_terms || [])];
      renderTerms(data.original_terms || [], data.expanded_terms || []);
      break;
    }
    case 'keyword_search':
      markStage('keyword_search', 'done', `${data.time_ms} мс · ${data.results.length} рез.`);
      markStage('done', 'active', '');
      renderResults(data.results, pending.terms || []);
      break;
    case 'done':
      markStage('done', 'done', `разом ${Math.round(performance.now() - pending.startedAt)} мс`);
      finish();
      break;
    case 'error':
      for (const s of STAGES) {
        const el = document.querySelector(`[data-stage="${s}"]`);
        if (el.classList.contains('active')) markStage(s, 'error', 'помилка');
      }
      showMessage(`Помилка: ${data.message || data.code}`, true);
      finish();
      break;
    default:
      break;
  }
}

function finish() {
  pending = null;
  $('search-btn').disabled = false;
}

// ---------- rendering (textContent only, no innerHTML) ----------

function renderTerms(original, expanded) {
  const box = $('terms');
  box.replaceChildren();
  const label = document.createElement('span');
  label.textContent = 'Терми:';
  box.append(label);
  for (const t of original) box.append(chip(t, 'chip orig'));
  for (const t of expanded) box.append(chip(t, 'chip'));
  box.hidden = original.length + expanded.length === 0;
}

function chip(text, cls) {
  const el = document.createElement('span');
  el.className = cls;
  el.textContent = text;
  return el;
}

function renderResults(results, terms) {
  const list = $('results');
  list.replaceChildren();
  if (results.length === 0) {
    showMessage('Нічого не знайдено', false);
    return;
  }
  const max = results[0].score || 1;
  for (const r of results) {
    const li = document.createElement('li');
    li.className = 'result';

    const head = document.createElement('div');
    head.className = 'result-head';
    const doc = document.createElement('span');
    doc.className = 'doc';
    doc.textContent = r.doc_id;
    const score = document.createElement('span');
    score.className = 'score';
    score.textContent = `score ${r.score.toFixed(3)}`;
    head.append(doc, score);

    const bar = document.createElement('div');
    bar.className = 'bar';
    const fill = document.createElement('span');
    fill.style.width = `${Math.max(4, (r.score / max) * 100)}%`;
    bar.append(fill);

    const snippet = document.createElement('p');
    snippet.className = 'snippet';
    highlight(snippet, r.snippet, terms);

    li.append(head, bar, snippet);
    list.append(li);
  }
}

/** Appends text to el, wrapping whole-word matches of terms in <mark>. */
function highlight(el, text, terms) {
  const words = terms.filter(Boolean).map((t) => t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'));
  if (words.length === 0) {
    el.textContent = text;
    return;
  }
  const re = new RegExp(`\\b(${words.join('|')})\\b`, 'gi');
  let last = 0;
  for (const m of text.matchAll(re)) {
    el.append(document.createTextNode(text.slice(last, m.index)));
    const mark = document.createElement('mark');
    mark.textContent = m[0];
    el.append(mark);
    last = m.index + m[0].length;
  }
  el.append(document.createTextNode(text.slice(last)));
}

// ---------- forms ----------

$('search-form').addEventListener('submit', async (event) => {
  event.preventDefault();
  const query = $('query').value.trim();
  if (!query || pending) return;

  resetPipeline();
  history.replaceState(null, '', `?q=${encodeURIComponent(query)}`);
  $('search-btn').disabled = true;
  pending = { query, startedAt: performance.now(), terms: [] };
  markStage('query_expansion', 'active', $('expand').checked ? 'запит до LLM…' : 'пропущено');

  try {
    const ws = await openSocket();
    ws.send(JSON.stringify({
      query,
      expand: $('expand').checked,
      top_k: Number($('top-k').value) || 10,
    }));
  } catch (err) {
    markStage('query_expansion', 'error', 'помилка');
    showMessage(err.message, true);
    finish();
  }
});

$('index-form').addEventListener('submit', async (event) => {
  event.preventDefault();
  const btn = $('index-btn');
  const out = $('index-result');
  btn.disabled = true;
  out.textContent = 'будується…';
  try {
    const res = await fetch('/api/index', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ threads: Number($('threads').value) }),
    });
    const body = await res.json();
    out.textContent = res.ok
      ? `${body.documents_indexed.toLocaleString('uk-UA')} документів за ${body.time_ms} мс`
      : `помилка: ${body.error.message}`;
  } catch {
    out.textContent = 'сервер недоступний';
  } finally {
    btn.disabled = false;
    refreshStatus();
  }
});

refreshStatus();
setInterval(refreshStatus, 5000);

// Deep link: /?q=query runs the search immediately (shareable search URLs).
const initialQuery = new URLSearchParams(location.search).get('q');
if (initialQuery) {
  $('query').value = initialQuery;
  $('search-form').requestSubmit();
}
