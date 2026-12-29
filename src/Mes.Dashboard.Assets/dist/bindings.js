export const kinds = {
  line: '折线图', pie: '饼图', bar: '柱状图', kpi: '指标卡', table: '明细表', text: '文本'
};
export const colors = ['#46a8ff', '#23cba7', '#b39cff', '#ffb650', '#fe8a9b', '#8ac8ff'];
export const metrics = {
  iot: { latest: '最新有效值', avg: '平均值', min: '最小值', max: '最大值', quality: '采样质量分布', samples: '采样明细' },
  orders: { count: '工单数', closedRate: '已关闭占比', status: '工单状态分布', plan: '各产品计划量', details: '工单明细' }
};
const choices = {
  line: { iot: ['avg', 'min', 'max'] },
  pie: { orders: ['status'], iot: ['quality'] },
  bar: { orders: ['plan', 'status'], iot: ['quality', 'avg', 'min', 'max'] },
  kpi: { iot: ['latest', 'avg', 'min', 'max'], orders: ['count', 'closedRate'] },
  table: { orders: ['details', 'plan', 'status'], iot: ['samples', 'quality'] },
  text: {}
};

export function sources(kind, catalog) {
  return Object.keys(choices[kind]).filter(s => s === 'iot' ? catalog.canIot : catalog.canOrders);
}
export function metricOptions(kind, source) {
  return choices[kind][source].map(key => [key, metrics[source][key]]);
}
export function binding(kind, catalog, source = sources(kind, catalog)[0]) {
  if (!source) return null;
  const b = { source, metric: choices[kind][source][0], hours: source === 'iot' ? 1 : 0,
    product: '', status: null, device: '', point: '', unit: '' };
  if (source === 'iot') Object.assign(b, catalog.points[0]);
  return b;
}
export function widget(kind, catalog, x, y, w, h) {
  return { id: crypto.randomUUID(), kind, x, y, w, h, title: kinds[kind],
    color: colors[Object.keys(kinds).indexOf(kind)], text: kind === 'text' ? '车间生产概览' : '',
    binding: binding(kind, catalog) };
}

export function example(catalog) {
  const widgets = [];
  function add(kind, title, metric, box, point) {
    const component = widget(kind, catalog, ...box);
    component.title = title;
    component.binding.metric = metric;
    // 模板只预选明确的演示点位，现场设备需设计者手动确认。
    if (point) Object.assign(component.binding, point);
    widgets.push(component);
  }
  const demo = (device, point) => catalog.points.find(p => p.device === device && p.point === point)
    ?? { device: '', point: '', unit: '' };
  if (catalog.canIot) {
    add('kpi', 'PLC · 最新值', 'latest', [0, 0, 4, 4], demo('PLC-DEMO', 'Setpoint'));
    add('line', '温度趋势', 'avg', [4, 0, 4, 5], demo('HZ-DEMO', 'Temperature'));
    add('line', '湿度趋势', 'avg', [8, 0, 4, 5], demo('HZ-DEMO', 'Humidity'));
    widgets[2].color = colors[1];
  }
  if (catalog.canOrders) {
    add('pie', '工单状态', 'status', [0, 4, 4, 8]);
    add('bar', '各产品计划量', 'plan', [4, 5, 8, 7]);
  }
  return { name: '车间概览', widgets, refreshSeconds: 30, schema: 1 };
}
