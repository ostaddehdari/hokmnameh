// Isolated CI only: a development API bound to 127.0.0.1 with a throwaway database.
const base = process.env.HOKM_DEV_PHONE_BASE;
if (!base?.startsWith('http://127.0.0.1:')) throw new Error('Local dev base required');
const phone = '+12025550123'; // reserved fictional test number
async function call(path, body, token) {
  const response = await fetch(base + path, {
    method: body ? 'POST' : 'GET',
    headers: { ...(body ? {'Content-Type':'application/json'} : {}),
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
console.log('PASS: local-only fake phone guest upgrade, wrong code, one-time challenge and repeat login');
