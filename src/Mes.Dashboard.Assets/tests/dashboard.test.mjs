import { test } from 'node:test';
import assert from 'node:assert/strict';
import { chromium } from 'playwright-core';
import { fileURLToPath } from 'node:url';

// 真实 Chromium、GridStack 和 ECharts；拦截所有请求，不访问任何现场数据或外部网络。
async function pageFor(t, desktop) {
  const browser = await chromium.launch({ channel: process.env.MES_BROWSER || 'msedge', headless: true });
  t.after(() => browser.close());
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
  page.setDefaultTimeout(6000);
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  t.after(() => assert.deepEqual(errors, []));
  await page.route('**/*', route => {
    const url = new URL(route.request().url());
    if (url.hostname !== (desktop ? 'dashboard.local' : 'viewer.local')) return route.abort();
    const path = fileURLToPath(new URL('../dist' + url.pathname, import.meta.url));
    return route.fulfill({ path });
  });
  page.on('dialog', dialog => dialog.accept());
  return page;
}

test('拖入、移动、缩放、配置、撤销、保存、重开、复制与预览', async t => {
  const page = await pageFor(t, true);
  await page.addInitScript(() => {
    let reply, draft;
    window.actions = [];
    window.chrome.webview = {
      addEventListener(_, fn) { reply = fn; },
      postMessage({ action, payload, id }) {
        window.actions.push(action);
        let result = null;
        if (action === 'init') result = { canPublish: true, catalog: {
          points: [{ device: 'P1', point: 'Speed', unit: 'rpm' }, { device: 'P2', point: 'Temp', unit: '℃' }],
          products: ['A'], canIot: true, canOrders: true
        }};
        if (action === 'save') result = draft = { ...structuredClone(payload), id: 'A', version: 1 };
        if (action === 'list') result = [{ id: draft.id, version: 1, name: draft.layout.name, published: true }];
        if (action === 'load') result = structuredClone(draft);
        if (action === 'preview') result = { report: payload, data: Object.fromEntries(
          payload.layout.widgets.map(w => [w.id, { rows: [{ label: 'A', value: 10 }, { label: 'B', value: 20 }] }])) };
        queueMicrotask(() => reply({ data: { id, ok: true, result } }));
      }
    };
  });
  await page.goto('https://dashboard.local/index.html?mode=design');
  const button = name => page.getByRole('button', { name, exact: true });
  await button('折线图').dragTo(page.locator('.paper'), { targetPosition: { x: 20, y: 20 } });
  await page.locator('.tile').waitFor();
  await page.getByLabel('设备', { exact: true }).selectOption('P2');
  assert.equal(await page.getByLabel('点位 / 单位').innerText(), 'Temp ℃');
  const item = page.locator('.grid-stack-item').first();
  const drag = async (target, dx, dy) => {
    const r = await target.boundingBox();
    const x = r.x + r.width / 2, y = r.y + r.height / 2;
    await page.mouse.move(x, y);
    await page.mouse.down();
    await page.mouse.move(x + dx, y + dy, { steps: 16 });
    await page.mouse.up();
  };
  await drag(item.locator('header'), 110, 62);
  assert.ok(Number(await item.getAttribute('gs-x')) > 0);
  await drag(item.locator('.ui-resizable-se'), 110, 62);
  assert.ok(Number(await item.getAttribute('gs-w')) > 4);
  const layout = await item.evaluate(el => ['gs-x', 'gs-y', 'gs-w', 'gs-h'].map(k => el.getAttribute(k)));
  await button('饼图').click();
  await button('删除组件').click();
  await button('撤销').click();
  assert.equal(await page.locator('.tile').count(), 2);
  await button('保存草稿').click();
  await button('＋ 新增').click();
  await button('我的报表').click();
  await button('编辑').click();
  assert.deepEqual(await item.evaluate(el => ['gs-x', 'gs-y', 'gs-w', 'gs-h'].map(k => el.getAttribute(k))), layout);
  assert.equal(await page.getByLabel('设备', { exact: true }).inputValue(), 'P2');
  await button('预览').click();
  await page.locator('#screen canvas').first().waitFor();
  assert.equal(await page.locator('#screen canvas').count(), 2);
  await button('返回设计').click();
  await button('发布').click();
  assert.ok(await page.evaluate(() => window.actions.includes('publish')));
  await button('我的报表').click();
  await button('复制').click();
  assert.match(await page.getByLabel('报表名称').inputValue(), /副本/);
  await button('车间概览示例').click();
  assert.equal(await page.locator('.paper .tile').count(), 5);
});

test('展示端登录、自适应、断网、撤权清屏、退出', async t => {
  const page = await pageFor(t, false);
  let status = 401, reads = 0;
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname;
    if (path === '/api/login' || path === '/api/logout') {
      status = path.endsWith('login') ? 200 : 401;
      return route.fulfill({ status: 204 });
    }
    if (status !== 200) return route.fulfill({ status });
    if (path === '/api/reports') return route.fulfill({ json: [{ id: 'a', name: '车间 A' }] });
    reads++;
    return route.fulfill({ json: {
      asOfUtc: new Date().toISOString(),
      report: { layout: { name: '车间 A', refreshSeconds: 10, widgets: [
        { id: 'x', kind: 'kpi', title: '温度', x: 0, y: 0, w: 4, h: 5, color: '#34beff' }
      ] } },
      data: { x: { sampleUtc: '2020-01-01T00:00:00Z', rows: [{ label: '温度', value: 23 }], unit: '℃' } }
    } });
  });
  await page.goto('https://viewer.local/index.html');
  await page.getByLabel('MES 账号').fill('demo');
  await page.getByLabel('密码').fill('demo');
  await page.getByText('登录看板').click();
  await page.getByText('23℃').waitFor();
  assert.equal(reads, 1);
  await page.getByText(/数据过期/).waitFor();
  for (const [width, height] of [[1920, 1080], [960, 720]]) {
    await page.setViewportSize({ width, height });
    const box = await page.locator('.board').boundingBox();
    assert.ok(Math.abs(box.width / box.height - 16 / 9) < 0.01);
    assert.ok(box.y + box.height <= height + 1);
  }
  await page.getByText('全屏').click();
  await page.getByText('退出全屏').click();
  status = 503;
  await page.getByRole('button', { name: '刷新' }).click();
  await page.getByText(/连接失败/).waitFor();
  status = 403;
  await page.getByRole('button', { name: '刷新' }).click();
  await page.getByText(/访问权限/).waitFor();
  assert.equal(await page.locator('.tile').count(), 0);
  await page.getByText('退出登录').click();
  await page.getByText('登录看板').waitFor();
});

test('客户端只读看板：慢请求不重入，恢复后读取新版本，停用即清屏', async t => {
  const page = await pageFor(t, true);
  await page.clock.install();
  await page.addInitScript(() => {
    let reply;
    window.reads = 0;
    window.chrome.webview = {
      addEventListener(_, fn) { reply = fn; },
      postMessage({ action, id }) {
        const done = result => reply({ data: { id, ok: true, result } });
        if (action === 'list') return done([{ id: 'a', name: '测试' }]);
        if (action !== 'snapshot') throw Error(action);
        const n = ++window.reads;
        const fail = code => reply({ data: { id, ok: false, code, error: '看板已停用' } });
        if (n === 2) { window.disconnect = () => fail(500); return; }
        if (n === 4) return fail(404);
        done({
          asOfUtc: new Date().toISOString(), data: {},
          report: { layout: { name: '测试', refreshSeconds: 10, widgets: [
            { id: 't', kind: 'text', title: '标题', text: '版本' + n, x: 0, y: 0, w: 4, h: 4, color: '#ffffff' }
          ] } }
        });
      }
    };
  });
  await page.goto('https://dashboard.local/index.html?mode=view');
  await page.getByText('版本1').waitFor();
  await page.clock.fastForward(11000);
  await page.clock.fastForward(31000);
  assert.equal(await page.evaluate(() => window.reads), 2);
  await page.evaluate(() => window.disconnect());
  await page.getByText(/连接失败/).waitFor();
  await page.clock.fastForward(11000);
  await page.getByText('版本3').waitFor();
  await page.clock.fastForward(11000);
  await page.getByText('看板已停用').waitFor();
  assert.equal(await page.locator('.tile').count(), 0);
});
