'use strict';

const bridge = window.chrome?.webview;
const main = document.getElementById('content');
const tabs = document.getElementById('tabs');
const refreshButton = document.getElementById('refresh');
const tooltip = document.getElementById('tooltip');
const openSessions = new Map();
const collapsed = new Set();
const scrolls = new Map();
const turnPages = new Map();
const formatter = new Intl.NumberFormat('en-US');
const state = {
  view: 'home', period: 'month', trend: '30', query: '', more: false,
  quotaOpen: false, quotaId: null, week: 0, currency: 'USD', format: 'csv'
};
let data, refreshTimer;

// All labels from the usage engine are inserted as text, never parsed as markup.
function el(tag, cls, ...children) {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  for (const child of children.flat()) {
    if (child !== null && child !== undefined && child !== false) node.append(child);
  }
  return node;
}

const paths = {
  home: 'M3 3h7v7H3z M14 3h7v7h-7z M3 14h7v7H3z M14 14h7v7h-7z',
  cost: 'M3 3v17h18 M7 14l4-5 4 3 6-7 M16 5h5v5',
  sources: 'M4 6a2 2 0 1 1 4 0 2 2 0 1 1-4 0 M12 6h9 M4 18a2 2 0 1 1 4 0 2 2 0 1 1-4 0 M12 18h9 M3 12h9 M16 12a2 2 0 1 1 4 0 2 2 0 1 1-4 0',
  export: 'M12 3v12 M7 10l5 5 5-5 M3 16v4h18v-4',
  tokens: 'M12 3 2 8l10 5 10-5z M2 12l10 5 10-5 M2 16l10 5 10-5',
  dollar: 'M12 2v20 M17 6H9a3 3 0 0 0 0 6h6a3 3 0 0 1 0 6H7',
  cache: 'M20 5c0 4-16 4-16 0s16-4 16 0v14c0 4-16 4-16 0V5 M4 12c0 4 16 4 16 0',
  chat: 'M4 4h16a1 1 0 0 1 1 1v11a1 1 0 0 1-1 1H9l-6 4V5a1 1 0 0 1 1-1z M7 9h10M7 13h6',
  search: 'M17 10a7 7 0 1 1-14 0 7 7 0 1 1 14 0M15.5 15.5 21 21',
  close: 'M6 6l12 12M6 18 18 6',
  folder: 'M2 6a2 2 0 0 1 2-2h6l3 3h7a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2z',
  right: 'm9 5 7 7-7 7', left: 'm15 5-7 7 7 7'
};
function icon(key, color = '', size = 16) {
  const ns = 'http://www.w3.org/2000/svg';
  const svg = document.createElementNS(ns, 'svg');
  const path = document.createElementNS(ns, 'path');
  path.setAttribute('d', paths[key]);
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('class', color);
  svg.setAttribute('width', size);
  svg.setAttribute('height', size);
  svg.setAttribute('aria-hidden', 'true');
  svg.append(path);
  return svg;
}
function button(content, click, cls = '', label = '') {
  const node = el('button', cls, content);
  node.type = 'button';
  if (label) node.setAttribute('aria-label', label);
  node.addEventListener('click', click);
  return node;
}
function hint(node, value) {
  if (value) node.dataset.tip = value;
  return node;
}
function card(cls, ...body) { return el('section', 'card ' + cls, ...body); }
function empty(text) { return el('div', 'empty', text); }
function sub(text) { return el('small', '', text); }
function head(name, action, note) {
  return el('div', 'heading', el('h2', '', name, note && sub(note)), action);
}
function choices(items, selected, change) {
  return el('div', 'segmented', items.map(([key, label]) => {
    const b = button(label, () => change(key), key === selected ? 'active' : '');
    b.setAttribute('aria-pressed', key === selected);
    return b;
  }));
}
const num = n => Number.isFinite(n) ? formatter.format(n) : '—';
const ratio = (a, b) => Number.isFinite(a) && b > 0 ? 100 * a / b : null;
const clamp = n => Math.min(100, Math.max(0, n || 0));
const pct = n => !Number.isFinite(n) ? '—' : (n > 0 && n < .01 ? '<0.01' : +n.toFixed(2)) + '%';
const seconds = n => Number.isFinite(n) ? +n.toFixed(2) + 's' : '—';
const shortDate = date => date?.slice(5).replace('-', '/') || '';
function short(n) {
  if (n >= 1e8) return +(n / 1e8).toFixed(2) + ' 亿';
  if (n >= 1e4) return +(n / 1e4).toFixed(2) + ' 万';
  return num(n);
}
function metric(key, label, value, color, note, tip) {
  return el('div', 'metric',
    el('div', 'k-label', icon(key, color), label),
    hint(el('div', 'value ellipsis ' + color, value), tip || value),
    hint(el('div', 'muted ellipsis', note), note));
}
function stats(s, fourth, scope = '今日', currency = 'USD') {
  return card('metrics',
    metric('tokens', scope + ' Token', short(s.total), 'cyan', '输入 ' + num(s.input), num(s.total) + ' token'),
    metric('dollar', scope + '费用 · ' + currency, money(s, currency), 'blue', '输出 ' + num(s.output)),
    metric('cache', '缓存输入占比', pct(ratio(s.cached, s.input)), 'purple', '缓存 ' + num(s.cached)),
    fourth);
}
function track(value, color) {
  const bar = el('i', color);
  bar.style.width = clamp(value) + '%';
  return el('div', 'track', bar);
}
function ring(value, color) {
  const node = el('div', 'ring', el('div', 'ring-label ' + color, pct(value)));
  node.style.background = 'conic-gradient(var(--' + color + ') ' + clamp(value) + '%, #343d4c 0)';
  return node;
}

function quota() {
  const list = el('div', 'quota-list');
  if (!data.limits.length) list.append(empty('暂无账号额度数据'));
  for (const q of data.limits.slice(0, state.more ? undefined : 2)) {
    const color = q.remaining <= 20 ? 'amber' : 'cyan';
    const reset = q.reset ? q.reset + ' 重置' : '重置时间未知';
    if (data.limits.length === 1) {
      list.append(el('div', 'single-limit', ring(q.remaining, color),
        el('div', '', el('div', 'limit-name', q.name + '剩余额度'), sub(reset))));
    } else {
      list.append(el('div', '', el('div', 'limit-line',
        hint(el('span', 'ellipsis', q.name), q.name),
        el('span', 'num ' + color, pct(q.remaining))),
        track(q.remaining, color), sub(reset)));
    }
  }
  const more = data.limits.length > 2 && button(state.more ? '收起' : '查看全部 ' + data.limits.length + ' 项',
    e => { e.stopPropagation(); state.more = !state.more; render(); }, 'more');
  const summary = (name, n) => el('div', '', sub(name), hint(el('div', 'num', short(n)), num(n)));
  const label = el('h2', '', '账号剩余额度');
  const panel = card('quota', el('div','heading', label, data.plan && el('span', 'plan ellipsis', data.plan)),
    list, more, el('div', 'quota-summary', summary('账号累计 Token', data.lifetime), summary('单日峰值', data.peak)));
  if (data.limits.length) {
    const toggle = button([state.quotaOpen ? '收起' : '每日消耗', icon('right','',12)], () => {
      state.quotaOpen = !state.quotaOpen;
      render();
    }, 'quota-toggle');
    toggle.setAttribute('aria-expanded', state.quotaOpen);
    label.append(toggle);
    panel.classList.add('expandable');
    panel.onclick = e => { if (!e.target.closest('button')) toggle.click(); };
  }
  return panel;
}

function quotaHistory() {
  if (!state.quotaOpen || !data.limits.length) return null;
  const q = data.limits.find(item => item.id === state.quotaId) || data.limits[0];
  const samples = new Map((q.days || []).map(day => [day.date, day]));
  const end = data.days.at(-1)?.date || q.days?.at(-1)?.date;
  const today = Date.parse(end);
  const dayMs = 86400000;
  const weeks = samples.size && end ? Math.floor((today - Date.parse(q.days[0].date)) / (7 * dayMs)) : 0;
  state.week = Math.max(0, Math.min(state.week, weeks));
  const period = el('select');
  period.setAttribute('aria-label', '额度窗口');
  data.limits.forEach((limit, i) => period.add(new Option(limit.name, i, false, q === limit)));
  period.onchange = () => {
    state.quotaId = data.limits[period.selectedIndex].id;
    state.week = 0;
    period.blur();
    render();
  };
  const page = diff => {
    const b = button(diff > 0 ? '前 7 天' : '后 7 天', () => { state.week += diff; render(); }, 'action');
    b.disabled = diff > 0 ? state.week >= weeks : !state.week;
    return b;
  };
  const controls = el('div', 'actions', period, page(1), page(-1));
  const days = [];
  for (let i = 6; i >= 0 && end; i--) {
    const date = new Date(today - (state.week * 7 + i) * dayMs).toISOString().slice(0, 10);
    const d = samples.get(date);
    const value = d ? (d.partial ? '≥' : '') + num(d.points) : '—';
    days.push({ label: shortDate(date), value: d?.points, caption: value,
      tip: date + '\n' + (d ? value + ' 个百分点' : '无记录') });
  }
  const speed = (title, n) => el('span', '', title + ' ',
    el('b', 'mono', Number.isFinite(n) ? num(n) + ' 个百分点/小时' : '采样中'));
  return card('quota-history', head('每日额度消耗', controls, '百分点'),
    el('div', 'chart-note muted', speed('近期消耗', q.pace), speed('到重置可用', q.budget),
      q.forecast && el('span', 'cyan', q.forecast)),
    bars(days));
}

function bars(items) {
  if (!items.length) return empty('暂无用量记录');
  const max = Math.max(1, ...items.map(d => d.value || 0));
  const tick = Math.ceil(items.length / 5);
  return el('div', 'bars', items.map((item, i) => {
    const bar = el('i');
    bar.style.height = (item.value ? Math.max(2, clamp(100 * item.value / max)) : 0) + '%';
    const show = items.length <= 7 || i === items.length - 1 || (i % tick === 0 && i <= items.length - 1 - tick);
    return hint(el('div', 'column', item.caption && el('b', 'mono', item.caption), bar, show && el('span', '', item.label)), item.tip);
  }));
}
function dayTip(day) {
  return day.date + '\n' + (day.source ? num(day.tokens) + ' token · ' + day.source : '无记录');
}
function calendar(days) {
  if (!days.length) return empty('暂无活动记录');
  const max = Math.max(1, ...days.map(d => d.tokens));
  const cells = el('div', 'calendar');
  const offset = (new Date(days[0].date).getUTCDay() + 6) % 7;
  days.forEach((day, i) => {
    const level = Math.ceil(Math.sqrt(day.tokens / max) * 5);
    const cell = hint(el('i', 'level' + level), dayTip(day));
    if (!i) cell.style.gridRowStart = offset + 1;
    cells.append(cell);
  });
  const legend = el('div', 'scale', '少', [0,1,2,3,4,5].map(i => el('i', 'level' + i)), '多');
  return [cells, el('div', 'axis', days[0].date, legend, days.at(-1).date)];
}
function trend() {
  const days = data.days.slice(-Number(state.trend));
  const range = choices([['7','7 天'], ['30','30 天'], ['365','一年']], state.trend,
    key => { state.trend = key; render(); });
  const sum = days.reduce((a, d) => a + d.tokens, 0);
  const note = el('div', 'chart-note muted', el('span', '', '合计 ' + short(sum)),
    el('span', '', '峰值 ' + short(Math.max(0, ...days.map(d => d.tokens)))),
    el('span', 'optional', '账号优先，本机补充'));
  return card('chart', head('Token 活动', range), note,
    state.trend === '365' ? calendar(days) : bars(days.map(d => ({
      label: shortDate(d.date), value: d.tokens, tip: dayTip(d)
    }))));
}
function peaks() {
  if (!data.hours.length) return null;
  const peak = Math.max(1, ...data.hours.map(h => h.tokens));
  return card('', head('高消耗时段', sub('近 7 天 · 按小时')),
    el('div', 'peaks', data.hours.map(h => el('div', 'peak', sub(h.time),
      el('div', 'num', short(h.tokens)), track(100 * h.tokens / peak, 'purple'),
      hint(el('div', 'muted ellipsis', h.source), h.source + '\n' + num(h.tokens) + ' token')))));
}

function table(cls, cols) {
  return el('table', cls, el('thead', '', el('tr', '', cols.map(([label, c]) => el('th', c, label)))), el('tbody'));
}
function td(value, cls = '', tip) {
  return hint(el('td', cls, value), tip || (typeof value === 'string' ? value : ''));
}
const projectKey = s => s.projectKey || s.project;
const title = s => s.title || s.project || '未命名会话';
function sessionRows() {
  const groups = new Map();
  const filter = state.query.trim().toLowerCase();
  for (const row of data.sessions) {
    if (filter && ![row.title, row.project, row.model].some(x => x?.toLowerCase().includes(filter))) continue;
    const key = projectKey(row);
    if (!groups.has(key)) groups.set(key, []);
    groups.get(key).push(row);
  }
  if (!groups.size) return empty(filter ? '没有匹配的会话' : '今天还没有本机会话记录');
  const grid = table('sessions', [['会话'], ['模型','left hide-narrow'], ['今日 Token'], ['累计 USD'],
    ['今日输入','hide-small'], ['其中缓存','hide-small']]);
  const body = grid.tBodies[0];
  for (const [key, sessions] of groups) {
    const first = sessions[0];
    const group = button([icon('right', '', 12), icon('folder', '', 15),
      el('span', 'ellipsis', first.project || '未分类'), sub(String(sessions.length)),
      el('span', 'cost cyan', '项目累计 ' + first.projectCost)], () => {
        collapsed.has(key) ? collapsed.delete(key) : collapsed.add(key);
        render();
      }, 'group-btn');
    group.setAttribute('aria-expanded', !collapsed.has(key));
    const cell = td(group);
    cell.colSpan = 6;
    body.append(el('tr', 'group', cell));
    if (collapsed.has(key)) continue;
    for (const row of sessions) {
      const link = button([el('span', 'ellipsis', title(row)), icon('right', '', 13)], () => visit(row.id), 'row-link');
      const tr = el('tr', 'session', td(link, '', title(row) + '\n最后活动 ' + row.last),
        td(row.model || '—', 'left model hide-narrow'), td(num(row.today.total)),
        td(row.all.cost, 'cyan'), td(num(row.today.input), 'hide-small'), td(num(row.today.cached), 'hide-small'));
      tr.onclick = event => { if (!link.contains(event.target)) visit(row.id); };
      body.append(tr);
    }
  }
  return grid;
}
function home() {
  const n = new Set(data.sessions.map(projectKey)).size;
  const count = metric('chat', '今日活跃会话', num(data.sessions.length), 'amber', '共 ' + num(n) + ' 个项目');
  const summary = stats(data.today, count, '本机今日');
  const charts = el('div', 'pair', trend(), quota());
  const history = quotaHistory();
  const previous = main.querySelector('.home-page');
  if (previous) {
    // Leave the actual input in place so automatic updates cannot interrupt the IME.
    previous.querySelector('.metrics').replaceWith(summary);
    previous.querySelector('.pair').replaceWith(charts);
    const oldHistory = previous.querySelector('.quota-history');
    if (!history || !oldHistory?.querySelector('select:focus')) {
      oldHistory?.remove();
      if (history) charts.after(history);
    }
    previous.querySelector('.session-rows').replaceChildren(sessionRows());
    previous.querySelector('.peaks')?.parentElement.remove();
    const recent = peaks();
    if (recent) previous.append(recent);
    return previous;
  }
  const search = el('input');
  search.type = 'search';
  search.id = 'query';
  search.placeholder = '搜索会话、项目、模型';
  search.setAttribute('aria-label', search.placeholder);
  search.value = state.query;
  const rows = el('div', 'session-rows', sessionRows());
  search.addEventListener('input', () => { state.query = search.value; rows.replaceChildren(sessionRows()); });
  return el('div', 'page home-page', summary, charts, history,
    card('rows-card', head('本机会话', el('label', 'search', icon('search', '', 14), search), '今日活跃'), rows), peaks());
}

function composition(session) {
  const s = session.all;
  const item = (label, n, total, color) => hint(
    el('div', 'ring-block', ring(ratio(n, total), color), label, el('span', 'mono ' + color, short(n))),
    label + '\n' + num(n) + ' / ' + num(total));
  const used = ratio(session.context, session.window);
  return card('chart', head('Token 构成'),
    el('div', 'rings',
      item('输入 / 总量', s.input, s.total, 'blue'),
      item('缓存 / 输入', s.cached, s.input, 'cyan'),
      item('推理 / 输出', session.reasoning, s.output, 'purple')),
    el('div', 'context', el('div', 'limit-line', '最近请求上下文', el('span', 'num cyan', pct(used))),
      track(used, 'cyan'), sub(num(session.context) + ' / ' + num(session.window) + ' token')));
}
function turnList(session) {
  const all = session.turns;
  const count = 6;
  const pages = Math.ceil(all.length / count);
  const page = Math.min(turnPages.get(session.id) || 0, Math.max(0, pages - 1));
  const grid = table('turns', [['时间 / 状态'], ['Token / 占比'], ['TPS'], ['USD','hide-narrow'], ['时长'], ['首字','hide-narrow']]);
  for (const t of all.slice(page * count, (page + 1) * count)) {
    grid.tBodies[0].append(el('tr', '',
      td([el('span', 'mono date', t.time?.slice(0, 6)), el('span', 'mono', t.time?.slice(-8)), sub(t.state)], '', t.time),
      td([num(t.total), sub(pct(ratio(t.total, session.all.total)))]),
      td(Number.isFinite(t.tps) ? t.tps.toFixed(1) : '—', 'cyan turn-rate', '输出 ' + num(t.output) + ' token'),
      td(t.cost, 'hide-narrow'), td(seconds(t.seconds), 'turn-duration'), td(seconds(t.first), 'hide-narrow')));
  }
  const pageButton = delta => {
    const b = button(icon(delta < 0 ? 'left' : 'right', '', 14), () => {
      turnPages.set(session.id, page + delta);
      render();
    }, '', delta < 0 ? '上一页' : '下一页');
    b.disabled = page + delta < 0 || page + delta >= pages;
    return b;
  };
  return card('rows-card', head('对话轮次', sub(num(all.length) + ' 轮')),
    all.length ? grid : empty('尚无轮次记录'),
    pages > 1 && el('div', 'pager', pageButton(-1), sub((page + 1) + ' / ' + pages), pageButton(1)));
}
function detail(session) {
  const s = session.all;
  const models = table('platforms', [['模型'], ['总 Token'], ['输入','hide-small'], ['其中缓存','hide-small'], ['输出'], ['预估 USD']]);
  for (const {name, usage: u} of session.models) {
    models.tBodies[0].append(el('tr', '', td(name), td(num(u.total)), td(num(u.input), 'hide-small'),
      td(num(u.cached), 'hide-small'), td(num(u.output), 'purple'), td(u.cost, 'cyan')));
  }
  const turns = session.turns.slice(0, 20).reverse();
  const activity = turns.map((t, i) => ({
    label: '#' + (session.turns.length - turns.length + i + 1),
    value: t.output, tip: t.time + '\n输出 ' + num(t.output) + ' token'
  }));
  const isCurrent = data.sessions.some(row => row.id === session.id);
  return el('div', 'page',
    el('div', 'toolbar', el('div', 'title-line', hint(el('h1', 'ellipsis', title(session)), title(session)),
      el('small', 'ellipsis', session.project)),
      el('small', 'optional', (isCurrent ? '最后活动 ' : '历史快照 ') + session.last)),
    stats(s, metric('chat', '对话轮次', num(session.turns.length), 'amber',
      num(session.models.length) + ' 个模型'), '会话累计'),
    el('div', 'pair detail', turnList(session), composition(session)),
    el('div', 'pair detail',
      card('rows-card', head('模型统计'), session.models.length ? models : empty('尚无模型用量')),
      card('chart', head('每轮输出', sub('最近 ' + turns.length + ' 轮')), bars(activity))));
}

const periods = [['today','今日'], ['week','近 7 天'], ['month','近 30 天'], ['all','全部']];
function money(s, currency = state.currency) {
  if (currency === 'USD' && s.cost) return s.cost;
  if (!Number.isFinite(s.usd)) return '—';
  const value = s.usd * (currency === 'CNY' ? data.settings.rate : 1);
  const symbol = currency === 'CNY' ? '¥' : '$';
  if (!s.partial && value > 0 && value < .01) return '<' + symbol + '0.01';
  const amount = s.partial ? Math.floor(value * 100) / 100 : value;
  return (s.partial ? '≥' : '') + symbol + amount.toLocaleString('en-US', {
    minimumFractionDigits: 2, maximumFractionDigits: 2
  });
}

function rank(title, list, color) {
  const max = Math.max(0, ...list.map(item => item.usage.total));
  const rows = list.map(({name, usage}, i) => {
    const fill = track(ratio(usage.total, max), color);
    return el('div', 'rank-item', el('span', 'muted mono', String(i + 1)),
      hint(el('span', 'ellipsis', name), name), fill,
      hint(el('span', 'mono', short(usage.total)), num(usage.total) + ' token'),
      hint(el('span', 'mono ellipsis ' + color, money(usage)), money(usage)));
  });
  return card('ranking', head(title, sub('Token · ' + state.currency)), list.length ? rows : empty('暂无记录'));
}
function costComparison(s) {
  const fee = data.settings?.fee;
  const month = data.subscription;
  const parts = [];
  if (Number.isFinite(s.savings)) {
    parts.push(el('span', '', '预计缓存节省 ', el('b', 'cyan mono', money({usd:s.savings}))));
  }
  if (fee > 0 && month) {
    parts.push(el('span', '', '本月费用 ', el('b', 'mono', money(month)), ' / 订阅月费 ',
      el('b', 'mono', money({usd:fee}))));
    if (Number.isFinite(month.usd)) {
      const times = month.usd / fee;
      const value = month.partial ? Math.floor(times * 100) / 100 : times;
      parts.push(el('span', 'amber', '相当于月费的 ' + (month.partial ? '≥' : '') + value.toFixed(2) + ' 倍'));
    }
  } else {
    parts.push(button('设置订阅月费', () => { visit('sources'); sourceField('fee').focus(); }, 'more'));
  }
  return el('div', 'comparison muted', parts);
}
function costToolbar() {
  const controls = choices(periods, state.period, key => { state.period = key; render(); });
  const currency = choices([['USD','USD'], ['CNY','CNY']], state.currency,
    key => { state.currency = key; render(); });
  if (!data.settings?.rate) {
    currency.lastChild.disabled = true;
    hint(currency.lastChild, '请先在数据源中保存人民币汇率');
  }
  const format = el('select');
  format.setAttribute('aria-label', '导出格式');
  for (const [value, label] of [['csv','CSV'], ['json','JSON'], ['prom','Prometheus']]) {
    format.add(new Option(label, value, false, value === state.format));
  }
  format.onchange = () => { state.format = format.value; };
  const download = button([icon('export'), '导出'], () => bridge.postMessage('export:' + state.period + ':' + state.format), 'action');
  hint(download, '导出当前时段所有平台的用量明细（USD），不含独立对账报表');
  return el('div', 'toolbar expense-toolbar', controls, currency, el('div', 'actions', format, download));
}
function costActivity(ranks, scope) {
  if (!ranks?.trend || ranks.heat?.length !== 168) return null;
  const series = ranks.trend;
  const peak = series.reduce((best, p) => p.usd != null && (!best || p.usd > best.usd) ? p : best, null);
  const chart = card('chart',
    head('费用趋势', sub(scope === 'today' ? '按小时' : scope === 'all' ? '按月' : '按天')),
    peak ? el('div', 'muted', '峰值 ', el('span','cyan mono',money(peak)), ' · ' + peak.label) : null,
    peak ? bars(series.map(p => ({
      label: scope === 'today' ? p.label.slice(0, 2) : p.label, value:p.usd,
      tip: p.label + '\n' + (p.total ? money(p) + ' · ' + num(p.total) + ' token' : '暂无记录')
    }))) : empty('暂无可计价记录'));
  const grid = el('div', 'hour-grid');
  const max = Math.max(...ranks.heat);
  const weekdays = ['一','二','三','四','五','六','日'];
  const hour = i => String(i).padStart(2, '0');
  ranks.heat.forEach((value, i) => {
    const name = '周' + weekdays[Math.floor(i / 24)];
    const h = i % 24;
    if (h === 0) grid.append(sub(name));
    const block = hint(el('i'), name + ' ' + hour(h) + ':00\n' + num(value) + ' token');
    if (value && max) block.style.backgroundColor = 'rgba(103,217,203,' + (.18 + .82 * Math.sqrt(value / max)) + ')';
    grid.append(block);
  });
  grid.append(sub(''));
  for (let h = 0; h < 24; h++) grid.append(sub(h % 4 ? '' : hour(h)));
  return el('div','split',chart,card('chart',head('时段热力图', sub('按本机时间 · Token')), grid));
}
function costs() {
  const scope = state.period;
  const platforms = data.providers;
  const total = data.overall[scope];
  const active = platforms.filter(p => p[scope].total > 0);
  const ranks = data.rankings?.[scope];
  if (!data.settings?.rate) state.currency = 'USD';
  const segments = el('div', 'stack');
  const legend = el('div', 'legend');
  const colors = ['#67d9cb','#b197fa','#76affb','#edb875','#ef8dad','#86d898','#dcd793'];
  const grid = table('platforms', [['平台'], ['总 Token'], ['输入','hide-small'], ['缓存占比'], ['输出','hide-narrow'], ['费用 ' + state.currency]]);
  const compare = table('platforms', [['平台'], ...periods.map(([, label]) => [label])]);
  for (const [i, p] of platforms.entries()) {
    const s = p[scope];
    const share = ratio(s.total, total.total);
    if (share > 0) {
      const bar = el('i');
      const marker = el('i');
      bar.style.background = marker.style.background = colors[i % colors.length];
      bar.style.flexGrow = s.total;
      segments.append(hint(bar, p.name + '\n' + num(s.total) + ' token · ' + pct(share)));
      legend.append(el('div', 'legend-item', marker, p.name, sub(pct(share))));
    }
    grid.tBodies[0].append(el('tr', '',
      td([p.name, el('small', 'ellipsis', p.status)], '', p.status), td(num(s.total)),
      td(num(s.input), 'hide-small'), td(pct(ratio(s.cached, s.input)), 'purple', '缓存 ' + num(s.cached)),
      td(num(s.output), 'hide-narrow'), td(money(s), 'cyan')));
    compare.tBodies[0].append(el('tr', '', td(p.name),
      periods.map(([key]) => td(money(p[key]), key === scope ? 'cyan' : '', num(p[key].total) + ' token'))));
  }
  const page = main.querySelector('.cost-page') || el('div', 'page cost-page', costToolbar());
  const filter = scope + state.currency + Boolean(data.settings?.rate);
  if (page.dataset.filter && page.dataset.filter !== filter) page.firstElementChild.replaceWith(costToolbar());
  page.dataset.filter = filter;
  // Do not replace the export format control on the engine's one-second updates.
  const body = el('div', 'page cost-body',
    stats(total, metric('home', '活跃平台', num(active.length), 'amber', '共 ' + platforms.length + ' 个数据源'), '', state.currency),
    costComparison(total),
    card('', head('平台用量分布', sub('按 Token 占比')),
      active.length ? [segments, legend] : empty('当前时段暂无用量记录')),
    card('rows-card', head('分平台统计', el('small','optional','≥ 为已知费用下限')), grid),
    costActivity(ranks, scope),
    ranks && el('div', 'split', rank('项目用量排行', ranks.projects, 'cyan'), rank('模型用量排行', ranks.models, 'purple')),
    card('rows-card', head('跨时段费用', sub(state.currency)), compare));
  if (page.children.length > 1) page.lastElementChild.replaceWith(body);
  else page.append(body);
  return page;
}

// Reuse the settings form across snapshots and tabs. Never put a key in the snapshot or app state.
const sourcePage = document.getElementById('sources-view').content.firstElementChild.cloneNode(true);
const sourceField = id => sourcePage.querySelector('#' + id);
const pending = new Map();
const opFields = {
  settings: ['rate', 'fee', 'auto', 'save-settings'],
  balanceAdd: ['provider', 'alias', 'api-key', 'threshold', 'cancel-account', 'save-account'],
  balanceRefresh: ['refresh-balance'], syncPrices: ['sync']
};
let dirty = false;
let confirming = null;
let noticeTimer;
function notice(message, ok = true) {
  const node = document.getElementById('notice');
  clearTimeout(noticeTimer);
  node.className = ok ? 'cyan' : 'amber';
  node.textContent = message;
  node.hidden = false;
  noticeTimer = setTimeout(() => { node.hidden = true; }, ok ? 3500 : 6500);
}
function finish(op) {
  clearTimeout(pending.get(op));
  pending.delete(op);
  if (Object.hasOwn(opFields, op)) for (const id of opFields[op]) sourceField(id).disabled = false;
}
function action(op, args = {}) {
  if (pending.has(op)) return;
  for (const id of opFields[op] || []) sourceField(id).disabled = true;
  pending.set(op, setTimeout(() => {
    finish(op);
    notice('操作超时，请刷新后查看结果', false);
  }, 60000));
  bridge.postMessage('action:' + JSON.stringify({op, ...args}));
}
function showAccountForm(open) {
  const form = sourceField('account-form');
  form.hidden = !open;
  sourceField('add-account').setAttribute('aria-expanded', open);
  sourceField('add-account').disabled = open;
  if (open) {
    sourceField('alias').focus();
    form.scrollIntoView({block:'nearest'});
  } else {
    form.reset();
  }
}
function setPreferences(event) {
  for (const key of ['startup','alerts']) {
    const input = sourceField(key);
    input.disabled = false;
    input.checked = !!event[key];
  }
}
for (const key of ['startup','alerts']) {
  const input = sourceField(key);
  input.onchange = () => {
    const checked = input.checked;
    input.checked = !checked;
    bridge.postMessage(key + (checked ? ':on' : ':off'));
  };
}
sourceField('scan').onclick = refresh;
sourceField('copy').onclick = () => bridge.postMessage('claude:copy');
sourceField('import').onclick = () => bridge.postMessage('import');
sourceField('sync').onclick = () => action('syncPrices');
sourceField('settings-form').oninput = () => { dirty = true; };
sourceField('settings-form').onsubmit = e => {
  e.preventDefault();
  action('settings', {
    rate: Number(sourceField('rate').value),
    fee: Number(sourceField('fee').value),
    auto: sourceField('auto').checked
  });
};
sourceField('refresh-balance').onclick = () => action('balanceRefresh');
sourceField('add-account').onclick = () => showAccountForm(true);
sourceField('cancel-account').onclick = () => showAccountForm(false);
sourceField('provider').onchange = () => { sourceField('api-key').value = ''; };
sourceField('account-form').onsubmit = e => {
  e.preventDefault();
  const key = sourceField('api-key');
  if (!key.value.trim()) {
    notice('请输入 API Key', false);
    key.focus();
    return;
  }
  const provider = sourceField('provider').value;
  const alias = sourceField('alias').value.trim() || provider;
  try {
    action('balanceAdd', {provider, alias, key: key.value.trim(), threshold: Number(sourceField('threshold').value)});
  } finally { key.value = ''; }
};

function removeControl(label, op, id) {
  const key = op + ':' + id;
  function confirm(value) {
    confirming = value;
    sources();
  }
  if (confirming !== key) {
    return button(label, () => confirm(key), 'remove action');
  }
  return el('div', 'actions', button('取消', () => confirm(null), 'action'),
    button('确认' + label, () => {
      action(op, op === 'unlink' ? {name:id} : {id});
      confirm(null);
    }, 'action danger'));
}
function sources() {
  const settings = data.settings || {};
  if (!dirty) {
    sourceField('rate').value = settings.rate || '';
    sourceField('fee').value = settings.fee || '';
    sourceField('auto').checked = !!settings.auto;
  }
  sourceField('settings-error').textContent = settings.error || '';
  sourceField('price-status').textContent = settings.priceStatus || '暂无价格信息';
  sourceField('claude').textContent = settings.claudeStatus || 'Claude Code 状态栏';
  sourceField('scan').disabled = refreshButton.disabled;
  const reports = data.reports || [];
  const clients = data.providers.filter(p => !reports.some(r => r.name === p.name));
  sourceField('clients').replaceChildren(...clients.map(p =>
    el('div', 'setting-line client', el('span', '', el('i', 'dot' + (p.all.total ? ' available' : '')), p.name),
      hint(el('small', 'ellipsis', p.status), p.status))));
  sourceField('reports').replaceChildren(...reports.map(p =>
    el('div', 'setting-line report-row',
      el('div', 'source-label', el('strong', '', p.name), sub(p.status)),
      hint(el('span', 'mono cyan', short(p.all.total) + ' token · ' + p.all.cost), num(p.all.total) + ' token'),
      removeControl('解除关联', 'unlink', p.name))));
  const balances = data.balances || [];
  sourceField('balance-error').textContent = data.balanceError || '';
  sourceField('refresh-balance').disabled = !balances.length || pending.has('balanceRefresh');
  if (!balances.length) {
    sourceField('balances').replaceChildren(sub('支持 DeepSeek、Kimi 中国和 OpenRouter'));
  } else {
    sourceField('balances').replaceChildren(...balances.map(b =>
      el('div', 'setting-line balance-row',
        el('div', 'source-label', el('strong', '', b.alias === b.provider ? b.alias : b.provider + ' · ' + b.alias),
          sub([b.status, b.detail].filter(Boolean).join(' · '))),
        el('div', 'balance-amount',
          el('b', b.low ? 'amber' : 'cyan', (b.low ? '低余额 · ' : '') + (b.amount || '—')),
          sub('阈值 ' + num(b.threshold))),
        removeControl('删除', 'balanceRemove', b.id))));
  }
  return sourcePage;
}

const nav = document.getElementById('nav');
const permanent = [['home','用量概览'], ['cost','费用分析'], ['sources','数据源']];
function navigation() {
  nav.replaceChildren(...permanent.map(([key, text]) => {
    const active = state.view === key;
    const b = button([icon(key), text], () => visit(key), active ? 'active' : '');
    if (active) b.setAttribute('aria-current', 'page');
    return b;
  }));
  const previous = tabs.scrollLeft;
  const buttons = [];
  for (const [key, session] of openSessions) {
    const b = hint(button(el('span','',title(session)), () => visit(key), 'tab-name'), title(session));
    const active = state.view === key;
    if (active) b.setAttribute('aria-current', 'page');
    buttons.push(el('div', 'tab' + (active ? ' active' : ''), b,
      button(icon('close','',13), () => closeTab(key), 'close', '关闭 ' + title(session))));
  }
  tabs.replaceChildren(...buttons);
  tabs.scrollLeft = previous;
  tabs.querySelector('.active')?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
}
function visit(key) {
  if (!data) return;
  if (!permanent.some(([k]) => key === k)) {
    const row = data.sessions.find(s => s.id === key) || openSessions.get(key);
    if (!row) return;
    openSessions.set(key, row);
  }
  scrolls.set(state.view, main.scrollTop);
  if (state.view === 'sources' && key !== 'sources') {
    sourceField('api-key').value = '';
    confirming = null;
  }
  state.view = key;
  render(scrolls.get(key) || 0);
}
function closeTab(id) {
  openSessions.delete(id);
  turnPages.delete(id);
  if (state.view === id) visit('home');
  else navigation();
  scrolls.delete(id);
}
function render(scroll = main.scrollTop) {
  tooltip.hidden = true;
  navigation();
  if (!data) return;
  const view = state.view;
  const page = view === 'home' ? home() : view === 'cost' ? costs() :
    view === 'sources' ? sources() : detail(openSessions.get(view));
  if (page !== main.firstElementChild) main.replaceChildren(page);
  main.scrollTop = scroll;
}

function report(status, message) {
  document.body.dataset.status = status;
  const label = document.getElementById('status');
  label.textContent = message;
  hint(label, message);
}
function refresh() {
  if (!bridge || refreshButton.disabled) return;
  refreshButton.disabled = true;
  sourceField('scan').disabled = true;
  refreshTimer = setTimeout(() => {
    refreshButton.disabled = false;
    sourceField('scan').disabled = false;
    report('error', '刷新超时，请稍后重试');
  }, 45000);
  bridge.postMessage('refresh');
}
function receive(e) {
  const snapshot = e.data;
  if (snapshot?.event === 'tick') {
    for (const {id,seconds:elapsed,tps} of snapshot.rows) {
      const turn = data?.sessions.find(s => s.id === id)?.turns[0];
      if (!turn || turn.state !== '执行中') continue;
      Object.assign(turn, {seconds:elapsed, tps});
      if (state.view !== id || turnPages.get(id)) continue;
      const row = main.querySelector('.turns tbody tr');
      if (!row) continue;
      row.querySelector('.turn-rate').textContent = Number.isFinite(tps) ? tps.toFixed(1) : '—';
      const cell = row.querySelector('.turn-duration');
      cell.textContent = cell.dataset.tip = seconds(elapsed);
    }
    return;
  }
  if (snapshot?.event === 'preferences') return setPreferences(snapshot);
  if (snapshot?.event === 'notice') {
    const {op, ok, message} = snapshot;
    if (op) finish(op);
    if (ok && op === 'settings') dirty = false;
    if (ok && op === 'balanceAdd') showAccountForm(false);
    if (message) notice(message, ok);
    if (state.view === 'sources') sources();
    return;
  }
  if (snapshot?.schema !== 1) return;
  clearTimeout(refreshTimer);
  refreshButton.disabled = false;
  sourceField('scan').disabled = false;
  data = snapshot;
  for (const row of data.sessions) if (openSessions.has(row.id)) openSessions.set(row.id, row);
  report('ready', data.status || '已同步');
  document.getElementById('updated').textContent = '更新 ' + data.updated;
  render();
  const summary = ['AI Usage Tray', '今日 ' + short(data.today.total) + ' token'];
  for (const limit of data.limits.filter(q => /^\d+\s*(天|小时|分钟)$/.test(q.name)).slice(0, 2)) {
    summary.push(limit.name + '剩 ' + pct(limit.remaining));
  }
  bridge.postMessage('tooltip:' + summary.join(' · '));
  bridge.postMessage('rendered');
}

document.addEventListener('pointermove', e => {
  const text = e.target.closest('[data-tip]')?.dataset.tip;
  if (!text) { tooltip.hidden = true; return; }
  if (text !== tooltip.textContent) tooltip.textContent = text;
  tooltip.hidden = false;
  tooltip.style.left = Math.max(6, Math.min(e.clientX + 12, innerWidth - tooltip.offsetWidth - 8)) + 'px';
  const y = e.clientY + 16;
  tooltip.style.top = (y + tooltip.offsetHeight > innerHeight - 6 ? e.clientY - tooltip.offsetHeight - 10 : y) + 'px';
});
document.addEventListener('pointerleave', () => { tooltip.hidden = true; });
document.addEventListener('scroll', () => { tooltip.hidden = true; }, true);
document.addEventListener('keydown', e => {
  if (e.isComposing) return;
  if (e.key === 'Escape') {
    if (e.target.id === 'query' && e.target.value) return;
    if (state.view === 'sources' && confirming) { confirming = null; sources(); return; }
    if (state.view === 'sources' && !sourceField('account-form').hidden && !pending.has('balanceAdd')) {
      showAccountForm(false); return;
    }
    visit('home');
  } else if (e.key === 'F5' || (e.ctrlKey && e.key.toLowerCase() === 'r')) {
    e.preventDefault(); refresh();
  } else if (e.ctrlKey && e.key.toLowerCase() === 'w' && openSessions.has(state.view)) {
    e.preventDefault(); closeTab(state.view);
  }
});
refreshButton.addEventListener('click', refresh);
navigation();
if (bridge) {
  bridge.addEventListener('message', receive);
  bridge.postMessage('ready');
} else {
  report('error', '未连接本机统计引擎');
  refreshButton.disabled = true;
  main.replaceChildren(empty('请从桌面应用打开用量面板'));
}
