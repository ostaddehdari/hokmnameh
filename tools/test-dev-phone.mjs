// Isolated CI only: a development API bound to 127.0.0.1 with a throwaway database.
const base = process.env.HOKM_DEV_PHONE_BASE;
if (!base?.startsWith('http://127.0.0.1:')) throw new Error('Local dev base required');
const phone = '+12025550123'; // reserved fictional test number
const deviceId = '00000000-0000-4000-8000-000000000456';
async function call(path, body, token) {
  const response = await fetch(base + path, {
    method: body ? 'POST' : 'GET',
    headers: { ...(body ? {'Content-Type':'application/json'} : {}),
      'X-Hokm-Device-Id': deviceId,
      ...(token ? {Authorization: 'Bearer ' + token} : {}) },
    body: body ? JSON.stringify(body) : undefined
  });
  const value = await response.json().catch(() => null);
  return { status:response.status, value };
}
const guest = await call('/api/v1/identity/guest', {});
if (guest.status !== 201 || !guest.value?.accessToken) throw new Error('guest failed');
const request = await call('/api/v1/identity/dev-phone/request', {phone}, guest.value.accessToken);
if (request.status !== 200 || request.value?.phone !== phone || !request.value.challengeId)
  throw new Error('dev challenge failed');
const verifyPath = '/api/v1/identity/dev-phone/verify';
const wrong = await call(verifyPath, {challengeId:request.value.challengeId,phone,code:'00000'});
if (wrong.status !== 400) throw new Error('wrong code accepted');
const success = await call(verifyPath, {challengeId:request.value.challengeId,phone,code:'12345'});
if (success.status !== 200 || success.value.accountId !== guest.value.accountId ||
    success.value.nickname !== phone || !success.value.accessToken)
  throw new Error('guest upgrade did not preserve account');
const me = await call('/api/v1/identity/me', null, success.value.accessToken);
if (me.status !== 200 || me.value.accountId !== guest.value.accountId || me.value.nickname !== phone)
  throw new Error('phone session does not resolve to upgraded account');
const replay = await call(verifyPath, {challengeId:request.value.challengeId,phone,code:'12345'});
if (replay.status !== 400) throw new Error('challenge replay accepted');
const second = await call('/api/v1/identity/dev-phone/request', {phone});
if (second.status !== 200) throw new Error('second request failed');
const login = await call(verifyPath, {challengeId:second.value.challengeId,phone,code:'12345'});
if (login.status !== 200 || login.value.accountId !== guest.value.accountId)
  throw new Error('repeat phone login created another account');
const sessions = await call('/api/v1/identity/sessions', null, login.value.accessToken);
if (sessions.status !== 200 || !Array.isArray(sessions.value) ||
    sessions.value.length < 3 || sessions.value.filter(s => s.current).length !== 1)
  throw new Error('active sessions or current marker are incomplete');
const guestSessions = await call('/api/v1/identity/sessions', null, guest.value.accessToken);
const original = guestSessions.value?.find(s => s.current);
if (guestSessions.status !== 200 || !original?.id || !sessions.value.some(s => s.id === original.id))
  throw new Error('guest upgrade lost its original session');
if (original.deviceId !== deviceId || !original.lastSeenAt)
  throw new Error('guest device and last-seen tracking missing');
const outsider = await call('/api/v1/identity/guest', {});
if (outsider.status !== 201 || !outsider.value?.accessToken)
  throw new Error('second guest failed');
const outsiderSessions = await call('/api/v1/identity/sessions', null, outsider.value.accessToken);
const outsiderId = outsiderSessions.value?.find(s => s.current)?.id;
if (outsiderSessions.status !== 200 || !outsiderId ||
    sessions.value.some(s => s.id === outsiderId))
  throw new Error('session listing crossed accounts');
async function revoke(id, token) {
  return fetch(base + '/api/v1/identity/sessions/' + encodeURIComponent(id), {
    method:'DELETE', headers:{Authorization:'Bearer ' + token}
  });
}
if ((await revoke(outsiderId, login.value.accessToken)).status !== 404 ||
    (await call('/api/v1/identity/me', null, outsider.value.accessToken)).status !== 200)
  throw new Error('cross-account session revoke succeeded');
if ((await revoke(original.id, login.value.accessToken)).status !== 204 ||
    (await call('/api/v1/identity/me', null, guest.value.accessToken)).status !== 401 ||
    (await call('/api/v1/identity/me', null, login.value.accessToken)).status !== 200)
  throw new Error('selected session revoke did not isolate the target');
console.log('PASS: local-only phone guest upgrade, single-use challenge, own-session list and scoped revoke');
