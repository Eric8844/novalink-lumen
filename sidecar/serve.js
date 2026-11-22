// NovaLink Lumen · 在线音乐登录 sidecar
// 用法: node serve.js <netease|qq|kugou> <port>
// 约定: 启动成功后向 stdout 打一行 "READY <port>"；stdin 关闭或收到 /shutdown 即退出。
const http = require('node:http');

const provider = (process.argv[2] || '').toLowerCase();
const port = parseInt(process.argv[3] || '0', 10);

function say(s) { process.stdout.write(s + '\n'); }

if (provider === 'qq') {
  // QQ 直接跑社区包自己的 HTTP 路由（/login/qr/key|create|check、/search、
  // /getMusicPlay/:mid、/login/status、/getLyric/:mid…），数据面与 Folia 一致。
  // 会话持久化靠环境变量 QQ_AUTH_STATE_PATH / QQ_AUTH_SESSION_PATH / QQ_SESSION_SECRET，
  // 由 C# 侧 NodeSidecar 在启动前注入；缺了它们包会退回内存仓库，扫完必 800。
  const path = require('node:path');
  const net = require('node:net');
  process.env.PORT = String(port);
  process.env.AUTO_OPEN_EXPLORER = 'false';
  process.env.QQ_DISABLE_UPDATE_CHECK = 'true';
  const pkgRoot = path.dirname(require.resolve('@yakult-green-tea/qq-music-api/package.json'));
  require(pkgRoot);
  let tries = 0;
  const ping = () => {
    const sock = net.createConnection({ host: '127.0.0.1', port: port }, () => { sock.destroy(); say('READY ' + port); });
    sock.on('error', () => { sock.destroy(); if (++tries < 100) setTimeout(ping, 50); });
  };
  ping();
  const bye = () => process.exit(0);
  process.stdin.on('end', bye);
  process.stdin.on('close', bye);
  process.on('SIGTERM', bye);
  return;
}
const netease = () => require('@neteasecloudmusicapienhanced/api');
const kugou = () => require('kugoumusicapi');

function json(res, code, obj) {
  const body = JSON.stringify(obj);
  res.writeHead(code, { 'content-type': 'application/json; charset=utf-8', 'content-length': Buffer.byteLength(body) });
  res.end(body);
}

const routes = {
  async netease(path, query) {
    const api = netease();
    if (path === '/qr/key') {
      const r = await api.login_qr_key({ query: { type: 1 }, cookie: {} });
      return { code: 200, key: r?.body?.unikey || '' };
    }
    if (path === '/qr/create') {
      const r = await api.login_qr_create({ query: { key: query.key, qrimg: 'true' }, cookie: {} });
      return { code: 200, qrimg: r?.body?.qrimg || r?.body?.data?.qrimg || '' };
    }
    if (path === '/qr/check') {
      const r = await api.login_qr_check({ query: { key: query.key }, cookie: {} });
      return { code: r?.body?.code ?? -1, cookie: r?.body?.cookie || '' };
    }
    return null;
  },
  async kugou(path, query) {
    const api = kugou();
    if (path === '/qr/key') {
      const r = await api.login_qr_key({ cookie: {} });
      const data = r?.body?.data || {};
      return { code: 200, key: data.qrcode || '', qrimg: data.qrcode_img || '' };
    }
    if (path === '/qr/check') {
      // 酷狗在「二维码还没被扫」时会抛出非 Error 的对象（带 status/body），不能让它变成 500，
      // 否则前端会把「等待扫码」当成登录失败。这里统一翻译成状态码。
      try {
        const r = await api.login_qr_check({ key: query.key, cookie: {} });
        const data = r?.body?.data || {};
        return { code: data.status ?? -1, cookie: data.token ? `token=${data.token};userid=${data.userid}` : '' };
      } catch (e) {
        const status = e && (e.status ?? e.statusCode ?? e.body?.data?.status);
        return { code: status ?? 1, cookie: '' };
      }
    }
    return null;
  }
};

const srv = http.createServer(async (req, res) => {
  try {
    if (req.method === 'POST' && req.url === '/shutdown') { json(res, 200, { ok: true }); setTimeout(() => process.exit(0), 30); return; }
    const url = new URL(req.url, 'http://127.0.0.1');
    const q = Object.fromEntries(url.searchParams.entries());
    const handler = routes[provider];
    if (!handler) { json(res, 404, { error: 'unknown provider' }); return; }
    const out = await handler(url.pathname, q);
    if (!out) { json(res, 404, { error: 'unknown route' }); return; }
    json(res, 200, out);
  } catch (e) {
    json(res, 500, { error: String(e && e.message || e) });
  }
});

srv.listen(port, '127.0.0.1', () => say('READY ' + srv.address().port));
const bye = () => { srv.close(() => process.exit(0)); setTimeout(() => process.exit(0), 300); };
process.stdin.on('end', bye);
process.stdin.on('close', bye);
process.on('SIGTERM', bye);