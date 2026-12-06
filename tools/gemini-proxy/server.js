// Proxy Gemini: backend (Render Singapore) -> proxy (Render Oregon, Mỹ) -> Google.
// Google chặn Gemini API theo vị trí của server gọi tới, nên request phải đi ra từ Mỹ.
// Proxy không lưu API key: backend gửi kèm key trong header x-goog-api-key mỗi request.
import { createServer } from 'node:http';

const PORT = Number(process.env.PORT) || 10000;
const UPSTREAM = 'https://generativelanguage.googleapis.com';
// Chỉ cho gọi generateContent của một model, không mở toàn bộ API của Google.
const ALLOWED_PATH = /^\/v1beta\/models\/[A-Za-z0-9.\-]+:generateContent$/;
const MAX_BODY_BYTES = 20 * 1024 * 1024; // ảnh base64 gửi kèm prompt

function sendJson(res, status, message) {
  res.writeHead(status, { 'content-type': 'application/json' });
  res.end(JSON.stringify({ error: { code: status, message } }));
}

async function readBody(req) {
  const chunks = [];
  let size = 0;
  for await (const chunk of req) {
    size += chunk.length;
    if (size > MAX_BODY_BYTES) throw new Error('too-large');
    chunks.push(chunk);
  }
  return Buffer.concat(chunks);
}

const server = createServer(async (req, res) => {
  const path = new URL(req.url, 'http://proxy').pathname;

  // Render health check và kiểm tra nhanh trên trình duyệt.
  if (req.method === 'GET' && (path === '/' || path === '/healthz')) {
    res.writeHead(200, { 'content-type': 'text/plain' });
    res.end('ok');
    return;
  }

  if (req.method !== 'POST' || !ALLOWED_PATH.test(path)) {
    sendJson(res, 403, 'Path not allowed by proxy.');
    return;
  }

  const apiKey = req.headers['x-goog-api-key'];
  if (!apiKey) {
    sendJson(res, 401, 'Missing x-goog-api-key header.');
    return;
  }

  try {
    const body = await readBody(req);
    const upstream = await fetch(`${UPSTREAM}${path}`, {
      method: 'POST',
      headers: { 'content-type': 'application/json', 'x-goog-api-key': String(apiKey) },
      body,
      signal: AbortSignal.timeout(90_000),
    });
    res.writeHead(upstream.status, {
      'content-type': upstream.headers.get('content-type') ?? 'application/json',
    });
    res.end(Buffer.from(await upstream.arrayBuffer()));
  } catch (err) {
    if (err.message === 'too-large') sendJson(res, 413, 'Request body too large.');
    else sendJson(res, 502, `Proxy could not reach Gemini: ${err.message}`);
  }
});

server.listen(PORT, () => console.log(`gemini-proxy listening on ${PORT}`));
