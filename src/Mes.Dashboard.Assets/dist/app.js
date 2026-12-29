import { startViewer } from './viewer.js';

const host = location.origin === 'https://dashboard.local' && window.chrome?.webview;
const pending = new Map();
let sequence = 0;
if (host) host.addEventListener('message', ({ data }) => {
  const job = pending.get(data.id);
  if (!job) return;
  pending.delete(data.id);
  if (data.ok) job.resolve(data.result);
  else job.reject(Object.assign(new Error(data.error), { code: data.code }));
});

async function request(action, payload = {}) {
  if (host) {
    return new Promise((resolve, reject) => {
      const id = ++sequence;
      pending.set(id, { resolve, reject });
      host.postMessage({ id, action, payload });
    });
  }
  const post = action === 'login' || action === 'logout';
  const path = post ? action : action === 'list' ? 'reports' : `reports/${encodeURIComponent(payload.id)}`;
  const response = await fetch(`/api/${path}`, {
    method: post ? 'POST' : 'GET',
    headers: { 'Content-Type': 'application/json', 'X-Dashboard': '1' },
    body: post ? JSON.stringify(payload) : undefined,
    cache: 'no-store', signal: AbortSignal.timeout(30000)
  });
  if (!response.ok) {
    const message = {
      401: post ? '账号或密码不正确' : '会话已过期，请重新登录',
      403: '没有看板或对应数据源的访问权限',
      404: '看板已停用或不存在',
      429: '操作过于频繁，请稍后重试'
    }[response.status] || '服务暂不可用，请稍后重试';
    throw Object.assign(new Error(message), { code: response.status });
  }
  return response.status === 204 ? null : response.json();
}

let toastTimer;
function notify(message) {
  const toast = document.querySelector('#toast');
  toast.textContent = message;
  toast.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => toast.hidden = true, 4000);
}

const app = document.querySelector('#app');
const context = { app, request, desktop: !!host, notify };
try {
  if (host && new URLSearchParams(location.search).get('mode') === 'design') {
    const css = document.createElement('link');
    css.rel = 'stylesheet';
    css.href = './vendor/gridstack.min.css';
    const script = document.createElement('script');
    script.src = './vendor/gridstack-all.js';
    await Promise.all([css, script].map(el => new Promise((resolve, reject) => {
      el.onload = resolve;
      el.onerror = () => reject(new Error('未找到本地设计器资源'));
      document.head.append(el);
    })));
    const { startDesigner } = await import('./designer.js');
    await startDesigner(context);
  } else {
    await startViewer(context);
  }
} catch (e) {
  app.replaceChildren();
  const p = document.createElement('p');
  p.className = 'empty';
  p.textContent = e.message || '加载失败，请检查本地资源和数据库配置。';
  if (host) p.append(' 请关闭并重新打开此页。');
  else {
    const retry = document.createElement('button');
    retry.textContent = '重新加载';
    retry.onclick = () => location.reload();
    p.append(retry);
  }
  app.append(p);
}
