import { node, disposeCharts, renderTile, renderBoard } from './viewer.js';
import { kinds, example, widget, sources, metricOptions, binding } from './bindings.js';

const emptyId = '00000000-0000-0000-0000-000000000000';
const icons = {
  line: 'M3 18L10 9l6 5 12-11', pie: 'M14 3a11 11 0 1 0 11 11H14z M18 2v8h8a10 10 0 0 0-8-8z',
  bar: 'M4 23V13h4v10zM13 23V3h4v20zM22 23V8h4v15z', kpi: 'M2 4h26v18H2zM7 10h6m-6 6h15',
  table: 'M2 4h26v19H2zM2 10h26M2 16h26M11 10v13', text: 'M4 8V4h22v4M15 4v18m-5 0h10'
};

export async function startDesigner({ app, request, notify }) {
  const { canPublish, catalog } = await request('init');
  app.innerHTML = `<section class="studio">
    <nav><button id="library">我的报表</button><button id="new">＋ 新增</button><button id="sample">车间概览示例</button>
    <span class="spacer"></span><span id="state"></span><button id="undo">撤销</button>
    <button id="preview">预览</button><button id="save">保存草稿</button><button id="publish" class="primary">发布</button></nav>
    <div class="workspace">
      <aside><h3>组件库</h3><p>拖到画布或点击添加</p><div id="palette"></div>
        <hr><button id="reloadCatalog">刷新数据源</button></aside>
      <div class="workarea">
        <div class="ruler"><span>画布 · 16 : 9</span><span id="count"></span></div>
        <div class="paper"><div class="grid-stack"></div><div id="hint">拖入第一个组件，或打开「车间概览示例」</div></div>
        <p>拖动标题移动组件，拖动右下角调整大小。选中后在右侧配置数据。</p>
      </div>
      <aside><h3>报表设置</h3><div id="settings"></div><hr><div id="properties"></div></aside>
    </div>
    <dialog id="reports"><nav><b>我的报表</b><span class="spacer"></span><button>关闭</button></nav><section></section></dialog>
    <dialog id="screen"><nav><b></b><span class="spacer"></span><button>返回设计</button></nav><div class="stage"><div class="board"></div></div></dialog>
  </section>`;
  const $ = selector => app.querySelector(selector);
  const paper = $('.paper'), canvas = $('.grid-stack'), studio = $('.studio');
  const reports = $('#reports'), screen = $('#screen');
  const grid = window.GridStack.init({ column: 12, row: 12, float: true, animate: false, margin: 4,
    handle: '.grid-stack-item-content', alwaysShowResizeHandle: true, cellHeight: paper.clientHeight / 12 }, canvas);
  new ResizeObserver(() => {
    if (paper.clientHeight) grid.cellHeight(paper.clientHeight / 12);
  }).observe(paper);
  let doc, selected, dirty, saved, data, previewTicket = 0, debounce, loading = false;
  const history = [];
  const tiles = new Map();
  const serialize = () => JSON.stringify(doc.layout);
  const items = () => doc.layout.widgets;
  const discard = () => !dirty || confirm('未保存的更改会丢失，确定继续吗？');
  const message = e => notify(e.message || '操作失败');

  function status() {
    const next = saved !== serialize();
    if (next !== dirty) request('dirty', { value: next }).catch(message);
    dirty = next;
    $('#state').textContent = dirty ? '未保存' : doc.version ? `草稿 v${doc.version}` : '新报表';
    $('#undo').disabled = !history.length;
    $('#count').textContent = `${items().length} / 24 个组件`;
    $('#hint').hidden = items().length !== 0;
  }

  function changed(before, refresh = true) {
    if (before === serialize()) return;
    history.push(before);
    if (history.length > 50) history.shift();
    status();
    if (refresh) queuePreview();
  }

  function paint(w) {
    renderTile(tiles.get(w.id), w, data?.data[w.id], data?.asOfUtc);
  }

  // 合并连续修改，旧数据返回后不能覆盖新的点位选择。
  function queuePreview() {
    const ticket = ++previewTicket;
    clearTimeout(debounce);
    data = null;
    items().forEach(paint);
    if (!items().length || items().some(w => w.binding?.source === 'iot' && !w.binding.device)) return;
    debounce = setTimeout(async () => {
      try {
        const result = await request('preview', doc);
        if (ticket !== previewTicket) return;
        data = result;
        items().forEach(paint);
      } catch (e) { if (ticket === previewTicket) message(e); }
    }, 420);
  }

  function select(id) {
    selected = id;
    tiles.forEach((tile, key) => tile.classList.toggle('selected', id === key));
    properties(items().find(w => w.id === id));
  }

  function redraw() {
    loading = true;
    disposeCharts(canvas);
    tiles.clear();
    grid.removeAll();
    for (const w of items()) {
      const { id, x, y, w: width, h } = w;
      const el = grid.addWidget({ id, x, y, w: width, h, minW: 2, minH: 2 });
      const tile = el.querySelector('.grid-stack-item-content');
      tile.classList.add('tile');
      tiles.set(id, tile);
      el.onpointerdown = () => select(id);
      paint(w);
    }
    loading = false;
    settings();
    select(selected);
    status();
  }

  grid.on('change', () => {
    if (loading) return;
    const before = serialize();
    for (const { id, x, y, w, h } of grid.engine.nodes) {
      const current = items().find(item => item.id === id);
      if (current) Object.assign(current, { x, y, w, h });
    }
    changed(before, false);
  });

  function open(document, isCopy = false) {
    doc = document;
    saved = isCopy ? '' : serialize();
    history.length = 0;
    data = null;
    selected = items()[0]?.id;
    redraw();
    queuePreview();
  }

  function create(layout = { name: '未命名报表', widgets: [], refreshSeconds: 30, schema: 1 }) {
    open({ id: emptyId, version: 0, layout }, !!layout.widgets.length);
  }

  function add(kind, position) {
    if (items().length >= 24) return notify('每张报表最多 24 个组件');
    const width = ['text', 'kpi'].includes(kind) ? 3 : 4;
    const height = ['text', 'kpi'].includes(kind) ? 3 : 5;
    const fits = (x, y) => items().every(w =>
      x >= w.x + w.w || x + width <= w.x || y >= w.y + w.h || y + height <= w.y);
    const places = [];
    for (let y = 0; y <= 12 - height; y++)
      for (let x = 0; x <= 12 - width; x++)
        if (fits(x, y)) places.push({ x, y });
    if (!places.length) return notify('没有足够的空位，请先缩小或移动现有组件');
    if (position) {
      const distance = p => Math.hypot(p.x - position.x, p.y - position.y);
      places.sort((a, b) => distance(a) - distance(b));
    }
    const before = serialize();
    const w = widget(kind, catalog, places[0].x, places[0].y, width, height);
    items().push(w);
    selected = w.id;
    redraw();
    changed(before);
  }

  for (const [kind, name] of Object.entries(kinds)) {
    const button = node('button', '');
    button.innerHTML = `<svg width="30" height="26" viewBox="0 0 30 26" aria-hidden="true"><path d="${icons[kind]}"/></svg>`;
    button.append(name);
    button.disabled = kind !== 'text' && !sources(kind, catalog).length;
    button.draggable = !button.disabled;
    button.ondragstart = e => e.dataTransfer.setData('application/x-mes-widget', kind);
    button.onclick = () => add(kind);
    $('#palette').append(button);
  }
  paper.ondragover = e => {
    if (e.dataTransfer.types.includes('application/x-mes-widget')) e.preventDefault();
  };
  paper.ondrop = e => {
    e.preventDefault();
    const kind = e.dataTransfer.getData('application/x-mes-widget');
    if (!Object.hasOwn(kinds, kind)) return;
    const rect = paper.getBoundingClientRect();
    add(kind, { x: Math.floor(12 * (e.clientX - rect.left) / rect.width),
      y: Math.floor(12 * (e.clientY - rect.top) / rect.height) });
  };

  function field(panel, caption, value, options, update, maxLength = 80) {
    const label = node('label', caption);
    const input = node(Array.isArray(options) ? 'select' : options === 'textarea' ? 'textarea' : 'input', '');
    input.setAttribute('aria-label', caption);
    if (Array.isArray(options)) {
      for (const [key, text] of options) input.add(new Option(text, key));
    } else {
      if (options !== 'textarea') input.type = options;
      input.maxLength = maxLength;
    }
    input.value = value;
    const edit = () => {
      const before = serialize();
      update(input.value);
      changed(before);
    };
    if (options === 'text' || options === 'textarea') input.oninput = edit;
    else input.onchange = edit;
    label.append(input);
    panel.append(label);
  }

  function settings() {
    const panel = $('#settings');
    panel.replaceChildren();
    field(panel, '报表名称', doc.layout.name, 'text', v => doc.layout.name = v);
    field(panel, '刷新间隔', doc.layout.refreshSeconds,
      [10, 30, 60, 300, 600, 1800, 3600].map(s => [s, `${s} 秒`]), v => doc.layout.refreshSeconds = Number(v));
  }

  function properties(w) {
    const panel = $('#properties');
    panel.replaceChildren(node('h3', w ? `${kinds[w.kind]}设置` : '组件设置'));
    if (!w) return panel.append(node('p', '选中画布上的组件进行设置'));
    field(panel, '组件标题', w.title, 'text', v => w.title = v);
    field(panel, '强调色', w.color, 'color', v => w.color = v);
    if (w.kind === 'text') field(panel, '文本内容', w.text, 'textarea', v => w.text = v, 500);
    else {
      const b = w.binding;
      field(panel, '数据源', b.source, sources(w.kind, catalog).map(s =>
        [s, s === 'iot' ? '设备采样 · PLC / 温湿度' : 'MES 工单']), v => {
        w.binding = binding(w.kind, catalog, v);
        properties(w);
      });
      if (b.source === 'iot') {
        const devices = [...new Set(catalog.points.map(p => p.device))];
        field(panel, '设备', b.device, [['', '请选择设备'], ...devices.map(v => [v, v])], v => {
          Object.assign(b, catalog.points.find(p => p.device === v) ?? { device: '', point: '', unit: '' });
          properties(w);
        });
        const points = catalog.points.filter(p => p.device === b.device);
        field(panel, '点位 / 单位', points.findIndex(p => p.point === b.point && p.unit === b.unit),
          points.map((p, i) => [i, `${p.point} ${p.unit}`]), v => Object.assign(b, points[Number(v)]));
        if (!points.length) panel.append(node('p', '请选择已有入库记录的设备和点位。'));
      } else {
        field(panel, '产品编码', b.product, [['', '全部产品'], ...catalog.products.map(p => [p, p])], v => b.product = v);
        field(panel, '工单状态', b.status ?? '', [['', '全部状态'], [0, '草稿'], [1, '已下达'], [2, '已关闭']],
          v => b.status = v === '' ? null : Number(v));
      }
      field(panel, '统计方式', b.metric, metricOptions(w.kind, b.source), v => b.metric = v);
      const ranges = [[1, '近 1 小时'], [8, '近 8 小时'], [24, '近 24 小时'], [168, '近 7 天'], [720, '近 30 天']];
      if (b.source === 'orders') ranges.unshift([0, '全部时间']);
      field(panel, b.source === 'iot' ? '采样时间' : '计划开始时间', b.hours, ranges, v => b.hours = Number(v));
    }
    const remove = node('button', '删除组件', 'danger');
    remove.onclick = () => {
      const before = serialize();
      doc.layout.widgets = items().filter(item => item !== w);
      selected = null;
      redraw();
      changed(before);
    };
    panel.append(remove);
  }

  async function run(action) {
    if (studio.inert) return;
    studio.inert = true;
    try { await action(); }
    catch (e) { message(e); }
    finally { studio.inert = false; }
  }

  async function save() {
    if (!dirty && doc.version) return;
    doc = await request('save', doc);
    saved = serialize();
    redraw();
  }
  $('#new').onclick = () => { if (discard()) create(); };
  $('#reloadCatalog').onclick = () => run(async () => {
    Object.assign(catalog, (await request('init')).catalog);
    select(selected);
    queuePreview();
    notify('已更新设备点位和工单产品列表');
  });
  $('#sample').onclick = () => {
    if (!catalog.canIot && !catalog.canOrders) return notify('需要设备报表或工单查看权限');
    if (discard()) create(example(catalog));
  };
  $('#undo').onclick = () => {
    if (!history.length) return;
    doc.layout = JSON.parse(history.pop());
    redraw();
    queuePreview();
  };
  $('#save').onclick = () => run(async () => { await save(); notify('草稿已保存'); });
  $('#publish').hidden = !canPublish;
  $('#publish').onclick = () => run(async () => {
    if (!confirm('保存并发布当前版本？展示端将在下次刷新时更新。')) return;
    await save();
    await request('publish', { id: doc.id, version: doc.version });
    notify('已发布到看板展示');
  });
  $('#preview').onclick = () => run(async () => {
    const snapshot = await request('preview', doc);
    screen.querySelector('b').textContent = doc.layout.name;
    screen.showModal();
    renderBoard(screen.querySelector('.board'), snapshot);
  });
  screen.onclose = () => disposeCharts(screen);
  for (const dialog of [reports, screen]) dialog.querySelector('button').onclick = () => dialog.close();

  async function library() {
    const list = await request('list');
    const panel = reports.querySelector('section');
    panel.replaceChildren();
    if (!list.length) panel.append(node('p', '暂无报表。可新建空白报表或使用车间概览示例。'));
    for (const report of list) {
      const row = node('div', '', 'report');
      row.append(node('b', report.name), node('small', `草稿 v${report.version} · ${report.published ? '展示中' : '未发布'}`));
      for (const copy of [false, true]) {
        const button = node('button', copy ? '复制' : '编辑');
        button.onclick = () => run(async () => {
          if (!discard()) return;
          const source = await request('load', { id: report.id });
          if (copy) {
            source.layout.name = source.layout.name.slice(0, 75) + ' · 副本';
            create(source.layout);
          } else open(source);
          reports.close();
        });
        row.append(button);
      }
      if (canPublish && report.published) {
        const disable = node('button', '停用', 'danger');
        disable.onclick = () => run(async () => {
          if (!confirm(`停用“${report.name}”？已发布版本将不再展示。`)) return;
          await request('disable', { id: report.id, version: report.version });
          await library();
        });
        row.append(disable);
      }
      panel.append(row);
    }
    if (!reports.open) reports.showModal();
  }
  $('#library').onclick = () => run(library);
  create();
}
