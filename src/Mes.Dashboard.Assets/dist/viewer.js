const number = new Intl.NumberFormat('zh-CN', { maximumFractionDigits: 4 });
const format = value => value == null ? '—' : number.format(value);
const time = value => new Date(value).toLocaleString('zh-CN', { hour12: false });
const charts = new Map();
const observer = new ResizeObserver(items => {
  for (const { target } of items) charts.get(target)?.resize();
});

export function disposeCharts(root) {
  for (const [el, chart] of charts) {
    if (!root.contains(el)) continue;
    observer.unobserve(el);
    chart.dispose();
    charts.delete(el);
  }
}

export function node(tag, text, className = '') {
  const el = document.createElement(tag);
  el.className = className;
  el.textContent = text;
  return el;
}

function drawChart(body, widget, series) {
  const pie = widget.kind === 'pie';
  const chart = window.echarts.init(body);
  charts.set(body, chart);
  observer.observe(body);
  const axis = { axisLabel: { color: '#a4b8d4', hideOverlap: true, fontSize: 11 },
    axisLine: { lineStyle: { color: '#314765' } }, axisTick: { show: false } };
  const rows = series.rows;
  const option = {
    animation: false,
    color: [widget.color, '#27d5b5', '#ffbd63', '#9e91ff', '#ff828e', '#8bc3ff'],
    textStyle: { fontFamily: 'Microsoft YaHei, sans-serif', color: '#dbe8ff' },
    tooltip: { trigger: pie ? 'item' : 'axis', renderMode: 'richText', confine: true },
    aria: { enabled: true }
  };
  if (pie) {
    option.legend = { type: 'scroll', bottom: 0, textStyle: { color: '#becde1', fontSize: 11 } };
    option.series = [{ type: 'pie', radius: ['42%', '71%'], center: ['50%', '43%'],
      label: { show: false }, emphasis: { label: { show: true, position: 'center', formatter: '{d}%' } },
      data: rows.map(r => ({ name: r.label, value: r.value })) }];
  } else {
    option.grid = { left: 8, right: 16, top: 13, bottom: 6, containLabel: true };
    option.xAxis = { ...axis, type: 'category', data: rows.map(r => r.label),
      axisLabel: { ...axis.axisLabel, width: 94, overflow: 'truncate' } };
    option.yAxis = { ...axis, type: 'value', scale: widget.kind === 'line',
      splitLine: { lineStyle: { color: '#263c57', type: 'dashed' } } };
    option.series = [{ type: widget.kind, data: rows.map(r => r.value), barMaxWidth: 40,
      showSymbol: rows.length < 24, areaStyle: { opacity: 0.1 }, connectNulls: false }];
  }
  chart.setOption(option);
}

// 设计、预览、客户端与网页均调用相同的组件绘制逻辑。数据标签始终按文本呈现。
export function renderTile(tile, widget, series, asOfUtc) {
  disposeCharts(tile);
  tile.style.setProperty('--accent', widget.color);
  const title = tile.querySelector('header') || node('header', '');
  title.textContent = widget.title;
  const body = node('div', '', 'visual');
  tile.replaceChildren(title, body);
  if (widget.kind === 'text') {
    body.append(node('div', widget.text, 'copy'));
    return;
  }
  if (series?.sampleUtc) {
    const stale = Date.parse(asOfUtc) - Date.parse(series.sampleUtc) > 300000;
    const stamp = node('small', (stale ? '数据过期 · ' : '') + time(series.sampleUtc), stale ? 'warn' : '');
    stamp.title = '最近采样时间';
    title.append(stamp);
  }
  if (series?.unit && widget.kind !== 'kpi') title.append(node('small', series.unit));
  if (!series?.rows.length || (widget.kind !== 'table' && series.rows.every(r => r.value == null))) {
    body.append(node('span', !series ? '待预览' : '暂无有效数据', 'empty'));
  } else if (widget.kind === 'kpi') {
    const value = node('strong', format(series.rows[0].value), 'metric');
    value.append(node('small', series.unit));
    body.append(value);
  } else if (widget.kind === 'table') {
    const table = node('table', '');
    for (const r of series.rows) {
      const tr = table.insertRow();
      tr.insertCell().textContent = r.label;
      tr.insertCell().textContent = format(r.value);
    }
    body.append(table);
  } else if (widget.kind === 'pie' && !series.rows.some(r => r.value > 0)) {
    body.append(node('span', '没有可计算的占比', 'empty'));
  } else {
    drawChart(body, widget, series);
  }
}

export function renderBoard(board, snapshot) {
  disposeCharts(board);
  board.replaceChildren();
  for (const widget of snapshot.report.layout.widgets) {
    const el = node('article', '', 'tile');
    el.style.gridArea = `${widget.y + 1} / ${widget.x + 1} / span ${widget.h} / span ${widget.w}`;
    board.append(el);
    renderTile(el, widget, snapshot.data[widget.id], snapshot.asOfUtc);
  }
}

export async function startViewer({ app, request, desktop, notify }) {
  let timer, busy = false, active = '', interval = 30, generation = 0;
  function clear() {
    generation++;
    clearTimeout(timer);
    disposeCharts(app);
    app.replaceChildren();
    busy = false;
  }

  function login() {
    clear();
    app.append(document.querySelector('#login').content.cloneNode(true));
    const form = app.querySelector('form');
    form.onsubmit = async event => {
      event.preventDefault();
      const submit = form.querySelector('button');
      submit.disabled = true;
      try {
        await request('login', Object.fromEntries(new FormData(form)));
        await show();
      } catch (e) {
        form.querySelector('[role=alert]').textContent = e.message;
      } finally {
        form.elements.password.value = '';
        submit.disabled = false;
      }
    };
  }

  async function show() {
    clear();
    const current = generation;
    app.innerHTML = `<section class="viewer">
      <nav><b>车间看板</b><select aria-label="选择看板"></select><span class="spacer"></span>
      <span class="stamp" role="status"></span><button id="refresh">刷新</button>
      <button id="fullscreen">全屏</button><button id="logout">退出登录</button></nav>
      <div class="stage"><div class="board"></div></div></section>`;
    const find = selector => app.querySelector(selector);
    const select = find('select'), board = find('.board'), stamp = find('.stamp');
    const refresh = find('#refresh');
    const empty = message => {
      disposeCharts(board);
      board.replaceChildren(node('p', message, 'empty'));
    };
    async function update(reloadList = false) {
      if (busy || current !== generation) return;
      clearTimeout(timer);
      busy = select.disabled = refresh.disabled = true;
      try {
        if (reloadList || !active) {
          const list = await request('list');
          if (current !== generation) return;
          select.replaceChildren(...list.map(item => new Option(item.name, item.id)));
          active = list.find(item => item.id === active)?.id || select.value;
          select.value = active;
        }
        if (!active) {
          stamp.textContent = '';
          empty('暂无已发布看板');
          return;
        }
        const snapshot = await request('snapshot', { id: active });
        if (current !== generation) return;
        interval = snapshot.report.layout.refreshSeconds;
        select.selectedOptions[0].textContent = snapshot.report.layout.name;
        stamp.classList.remove('warn');
        stamp.textContent = `更新于 ${time(snapshot.asOfUtc)} · ${interval} 秒刷新`;
        renderBoard(board, snapshot);
      } catch (e) {
        if (current !== generation) return;
        if (e.code === 401 && !desktop) return login();
        if ([401, 403, 404].includes(e.code)) {
          empty(e.message);
          if (e.code === 404) active = '';
          stamp.textContent = '';
        } else {
          stamp.classList.add('warn');
          stamp.textContent = '连接失败 · 数据未更新';
          if (!board.children.length) empty('暂时无法获取数据，将自动重试');
        }
      } finally {
        if (current === generation) {
          busy = select.disabled = refresh.disabled = false;
          timer = setTimeout(() => update(), interval * 1000);
        }
      }
    }
    refresh.onclick = () => update(true);
    select.onchange = () => {
      active = select.value;
      empty('正在加载…');
      update();
    };
    find('#fullscreen').onclick = async () => {
      try {
        if (desktop) {
          find('#fullscreen').textContent = await request('fullscreen') ? '退出全屏' : '全屏';
        } else if (document.fullscreenElement) await document.exitFullscreen();
        else await app.requestFullscreen();
      } catch (e) { notify(e.message); }
    };
    document.onfullscreenchange = () => {
      const button = find('#fullscreen');
      if (button) button.textContent = document.fullscreenElement ? '退出全屏' : '全屏';
    };
    const logout = find('#logout');
    logout.hidden = desktop;
    logout.onclick = async () => {
      clear();
      try { await request('logout'); }
      catch { notify('注销未确认，请关闭浏览器并检查网络。'); }
      login();
    };
    await update(true);
  }
  await show();
}
