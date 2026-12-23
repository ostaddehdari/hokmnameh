// Isolated fixture only. Never send real SMS or access production.
import assert from 'node:assert/strict';
const base = process.env.HOKM_SHAHHOKM_TEST_BASE;
const password = process.env.HOKM_SHAHHOKM_TEST_PASSWORD;
assert.ok(base?.startsWith('http://127.0.0.1:') && /^[0-9a-f]{64}$/.test(password ?? ''));
const path = base + '/hokmnameh/shahhokm';
async function post(route, fields, cookie) {
  return fetch(path + route, {
    method: 'POST', redirect: 'manual',
    headers: cookie ? { cookie } : {},
    body: new URLSearchParams(fields)
  });
}
let r = await fetch(path);
assert.equal(r.status, 200);
assert.match(await r.text(), /name='username'/);
assert.equal((await post('/settings', { csrf: 'bad' })).status, 401);
assert.equal((await post('/sms-test', { csrf: 'bad', consent: 'yes' })).status, 401);
assert.equal((await post('/login', { username: 'wrong', password })).status, 401);
r = await post('/login', { username: 'dastan', password });
assert.equal(r.status, 302);
const setCookie = r.headers.get('set-cookie');
assert.match(setCookie, /HttpOnly/i);
assert.match(setCookie, /Secure/i);
assert.match(setCookie, /SameSite=Strict/i);
assert.match(setCookie, /path=\/hokmnameh\/shahhokm/i);
const cookie = setCookie.split(';')[0];
r = await fetch(path, { headers: { cookie } });
assert.equal(r.status, 200);
assert.match(r.headers.get('cache-control'), /no-store/);
const html = await r.text();
assert.match(html, /داشبورد مدیریت حکم‌نامه/);
const csrf = html.match(/name='csrf' value='([A-F0-9]{64})'/)?.[1];
assert.ok(csrf);
assert.equal((await post('/settings', { csrf: 'bad' }, cookie)).status, 403);
assert.equal((await post('/sms-test', { csrf: 'bad', consent: 'yes' }, cookie)).status, 403);
assert.match(html, /آزمایشگاه پیامک/);
// The disposable database is the only target; no provider calls are made.
const fakeKey = 'ci-shahhokm-fixture-key-not-real';
r = await post('/settings', {
  csrf, apiKey: fakeKey, fromNumber: '+983000505', patternCode: 'ci-shah-pattern',
  codeVariable: 'verify_code', adminPhone: ''
}, cookie);
assert.equal(r.status, 302);
r = await fetch(path, { headers: { cookie } });
const after = await r.text();
assert.match(after, /آماده برای درخواست/);
assert.ok(!after.includes(fakeKey));
assert.equal((await post('/sms-test', { csrf, consent: 'no' }, cookie)).status, 400);
assert.equal((await post('/sms-test', { csrf, consent: 'yes' }, cookie)).status, 400); // no saved admin phone; no provider request
assert.match(after, /آخرین درخواست‌های پیامک/);
assert.equal((await post('/logout', { csrf }, cookie)).status, 302);
r = await fetch(path, { headers: { cookie } });
assert.match(await r.text(), /name='username'/);
console.log('PASS: ShahHokm login, credential rejection, secure session, CSRF and logout');
