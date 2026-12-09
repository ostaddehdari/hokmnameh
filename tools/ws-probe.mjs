// Isolated CI probe for authenticated server WebSocket frames. No bearer is logged.
import http from 'node:http';
import { randomBytes } from 'node:crypto';

export function connectRoom(base, path, token) {
  return new Promise((resolve, reject) => {
    const url = new URL(base + path);
    const request = http.request(url, { headers: {
      connection: 'Upgrade', upgrade: 'websocket',
      'sec-websocket-key': randomBytes(16).toString('base64'),
      'sec-websocket-version': '13', ...(token == null ? {} : { authorization: `Bearer ${token}` })
    } });
    request.setTimeout(5000, () => request.destroy(new Error('WebSocket handshake timed out')));
    request.on('response', response => {
      // Preserve only the status and body size for negative-handshake tests.
      // Never retain or log the response text (a privacy regression could put
      // sensitive data in it).
      let bodyBytes = 0;
      response.on('data', chunk => { bodyBytes += chunk.length; });
      response.on('error', reject);
      response.on('end', () => reject(Object.assign(
        new Error(`WebSocket refused with HTTP ${response.statusCode}`),
        { statusCode: response.statusCode, bodyBytes })));
      response.resume();
    });
    request.on('error', reject);
    request.on('upgrade', (response, socket, head) => {
      if (response.statusCode !== 101) { socket.destroy(); reject(new Error('Unexpected WebSocket status')); return; }
      const frames = new RoomFrames(socket);
      if (head.length) frames.receive(head);
      resolve(frames);
    });
    request.end();
  });
}

class RoomFrames {
  constructor(socket) {
    this.socket = socket;
    this.pending = Buffer.alloc(0);
    this.messages = [];
    this.waiters = [];
    socket.on('data', chunk => this.receive(chunk));
    socket.on('error', error => this.fail(error));
    socket.on('close', () => this.fail(new Error('WebSocket closed before expected frame')));
  }
  fail(error) {
    for (const waiter of this.waiters.splice(0)) waiter.reject(error);
  }
  receive(chunk) {
    this.pending = Buffer.concat([this.pending, chunk]);
    while (this.pending.length >= 2) {
      const marker = this.pending[1] & 127;
      const header = marker === 126 ? 4 : marker === 127 ? 10 : 2;
      if (this.pending.length < header) return;
      const length = marker === 126 ? this.pending.readUInt16BE(2) :
        marker === 127 ? Number(this.pending.readBigUInt64BE(2)) : marker;
      if (length > 65536) throw new Error('Oversized WebSocket test frame');
      if (this.pending.length < header + length) return;
      const type = this.pending[0] & 15;
      const body = this.pending.subarray(header, header + length);
      this.pending = this.pending.subarray(header + length);
      if (type === 1) {
        const message = JSON.parse(body.toString('utf8'));
        const waiter = this.waiters.shift();
        if (waiter) waiter.resolve(message); else this.messages.push(message);
      }
    }
  }
  read() {
    if (this.messages.length) return Promise.resolve(this.messages.shift());
    return new Promise((resolve, reject) => {
      const waiter = { resolve, reject };
      this.waiters.push(waiter);
      const timeout = setTimeout(() => {
        const index = this.waiters.indexOf(waiter);
        if (index >= 0) { this.waiters.splice(index, 1); reject(new Error('WebSocket state timeout')); }
      }, 5000);
      waiter.resolve = value => { clearTimeout(timeout); resolve(value); };
      waiter.reject = error => { clearTimeout(timeout); reject(error); };
    });
  }
  send(value) {
    const body = Buffer.from(JSON.stringify(value));
    const mask = randomBytes(4);
    const prefix = body.length < 126 ? Buffer.from([0x81, 0x80 | body.length]) :
      Buffer.from([0x81, 0xfe, body.length >> 8, body.length & 255]);
    const encoded = Buffer.alloc(body.length);
    for (let i = 0; i < body.length; i++) encoded[i] = body[i] ^ mask[i % 4];
    this.socket.write(Buffer.concat([prefix, mask, encoded]));
  }
  close() { this.socket.destroy(); }
}
