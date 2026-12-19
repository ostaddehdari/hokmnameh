// CI-only isolated PostgreSQL/API drill: no credentials, private hands or proof bytes are printed.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import { createDecipheriv, createHash, randomUUID } from 'node:crypto';
import { connectRoom } from './ws-probe.mjs';

const base = 'http://127.0.0.1:5080/hokmnameh';
async function request(path, token, method = 'GET', body) {
  for (let attempt = 0; attempt < 3; attempt++) {
    const response = await fetch(base + path, {
      method,
      headers: { ...(token ? { authorization: `Bearer ${token}` } : {}),
        ...(body ? { 'content-type': 'application/json' } : {}) },
      body: body ? JSON.stringify(body) : undefined
    });
    if (response.status === 429 && attempt < 2) {
      const header = response.headers.get('retry-after');
      const seconds = header == null ? 61 : Number(header);
      assert.ok(Number.isFinite(seconds) && seconds >= 1 && seconds <= 300,
        'rate limiter supplied an invalid Retry-After');
      await new Promise(resolve => setTimeout(resolve, seconds * 1000 + 250));
      continue; // The middleware rejected this request before invoking a game command.
    }
    assert.ok(response.ok, `${method} ${path} returned HTTP ${response.status}`);
    return response.json();
  }
  throw new Error('Unreachable request retry state');
}
// Test the actual JSON serializer boundary, not just the rules engine. Explicit
// allowlists make newly introduced wire properties require privacy review.
// Failure messages are fixed labels, never actual hand/proof JSON.
function onlyWireKeys(value, allowed, label) {
  assert.ok(value && typeof value === 'object' && !Array.isArray(value), label + ' object');
  assert.ok(Object.keys(value).every(key => allowed.includes(key)), label + ' undeclared field');
}
function validWireInts(value, count, min, max, label) {
  assert.ok(Array.isArray(value) && value.length === count &&
    value.every(x => Number.isInteger(x) && x >= min && x <= max), label + ' shape');
}
function assertDealPackets(payload, roomId, seat, snapshot, cursors) {
  assert.ok(Array.isArray(payload.publicRoundDeals) && Array.isArray(payload.privateRoundDeals) &&
    payload.publicRoundDeals.length === cursors.length && payload.privateRoundDeals.length === cursors.length,
    'deal events match the exact committed packet boundary');
  const ids = new Set();
  const guid = value => typeof value === 'string' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value);
  for (let i = 0; i < cursors.length; i++) {
    const pub = payload.publicRoundDeals[i], priv = payload.privateRoundDeals[i];
    const cursor = cursors[i], packetSize = cursor === 20 ? 5 : 4;
    onlyWireKeys(pub, ['metadata', 'dealCursor', 'packetCardsPerSeat', 'totalCardsPerSeat'], 'public deal packet');
    onlyWireKeys(priv, ['metadata', 'publicEventId', 'dealCursor', 'cards'], 'private deal packet');
    for (const meta of [pub.metadata, priv.metadata]) {
      onlyWireKeys(meta, ['schemaVersion', 'matchId', 'roundId', 'eventId', 'sequence', 'stateVersion',
        'rulesetVersion', 'timestamp', 'kind', 'visibility', 'recipientSeat'], 'deal event metadata');
      assert.ok(meta.schemaVersion === 1 && meta.matchId === roomId && meta.roundId === snapshot.round &&
        guid(meta.eventId) && !ids.has(meta.eventId) && Number.isSafeInteger(meta.sequence) &&
        meta.sequence === meta.stateVersion && meta.stateVersion > 0 && meta.stateVersion <= payload.stateVersion &&
        meta.rulesetVersion === snapshot.ruleset && typeof meta.timestamp === 'string' &&
        Number.isFinite(Date.parse(meta.timestamp)), 'deal event metadata context');
      ids.add(meta.eventId);
    }
    assert.ok(pub.metadata.visibility === 1 && pub.metadata.recipientSeat === null &&
      pub.metadata.kind === (cursor === 20 ? 4 : cursor === 36 ? 5 : 6) &&
      pub.dealCursor === cursor && pub.packetCardsPerSeat === packetSize && pub.totalCardsPerSeat === cursor / 4,
      'public deal exposes counts and metadata only');
    assert.ok(priv.metadata.visibility === 2 && priv.metadata.recipientSeat === seat &&
      priv.metadata.kind === (cursor === 20 ? 16 : 17) &&
      priv.metadata.sequence === pub.metadata.sequence && priv.publicEventId === pub.metadata.eventId &&
      priv.dealCursor === cursor, 'private deal bound to the seat and committed event');
    validWireInts(priv.cards, packetSize, 0, 51, 'private deal cards');
    const offset = cursor / 4 - packetSize;
    assert.ok(priv.cards.every((card, j) => card === snapshot.hand[offset + j]),
      'private deal packet matches only the authenticated seat hand');
  }
}
function assertSeatProjection(payload, roomId, seat, ownCount, websocket = false, cursors = []) {
  onlyWireKeys(payload, [
    'room', websocket ? 'state' : 'game', 'snapshotProof', 'stateVersion', 'cutStateVersion',
    'isYourCut', 'turnDeadline', 'isYourTurn', 'yourControl', 'controlEpoch', 'seatControls',
    'publicRoundDeals', 'privateRoundDeals',
    ...(websocket ? ['type', 'roomId'] : [])
  ], 'seat envelope');
  onlyWireKeys(payload.room, ['id', 'code', 'mode', 'rulesetVersion', 'playerCount',
    'phase', 'started', 'cutPhase', 'cutDeadline', 'practiceDifficulty'], 'room metadata');
  assert.ok(payload.room.id === roomId && (!websocket ||
    (payload.type === 'state' && payload.roomId === roomId)), 'projection bound to room');
  assert.ok(Array.isArray(payload.seatControls) && payload.seatControls.length === 4 &&
    payload.seatControls.every(value => ['human', 'practice-bot', 'replacement-bot', 'empty'].includes(value)),
    'public seat controls contain only control names');
  for (const key of ['stateVersion', 'controlEpoch']) {
    assert.ok(Number.isSafeInteger(payload[key]) && payload[key] >= 0, 'public version shape');
  }
  assert.ok((payload.cutStateVersion === null ||
    Number.isSafeInteger(payload.cutStateVersion)) && typeof payload.isYourTurn === 'boolean' &&
    typeof payload.isYourCut === 'boolean' &&
    ['human', 'replacement-bot'].includes(payload.yourControl), 'seat control shape');
  const isDeadline = value => value === null ||
    (typeof value === 'string' && Number.isFinite(Date.parse(value)));
  assert.ok(isDeadline(payload.turnDeadline) && isDeadline(payload.room.cutDeadline),
    'public deadline shape');
  assert.ok(typeof payload.room.code === 'string' && /^[A-Z0-9]{4,16}$/.test(payload.room.code) &&
    ['free', 'practice'].includes(payload.room.mode) &&
    payload.room.rulesetVersion === 'iranian-hokm-classic-v1' &&
    Number.isInteger(payload.room.playerCount) && payload.room.playerCount >= 1 &&
    payload.room.playerCount <= 4 && Number.isInteger(payload.room.phase) &&
    typeof payload.room.started === 'boolean' &&
    (payload.room.cutPhase === null || payload.room.cutPhase === 'CUT_PENDING') &&
    (payload.room.practiceDifficulty === null ||
      [0, 1, 2].includes(payload.room.practiceDifficulty)), 'room public scalar shape');
  const snapshot = payload[websocket ? 'state' : 'game'];
  if (ownCount === null) {
    assert.ok(snapshot === null && payload.snapshotProof === null,
      'pending cut contains no hand or private proof');
    assertDealPackets(payload, roomId, seat, snapshot, []);
    return [];
  }
  onlyWireKeys(snapshot, ['phase', 'yourSeat', 'hakem', 'turn', 'trump', 'round', 'hand',
    'handCounts', 'tricksWon', 'matchPoints', 'trick', 'lastTrick', 'observedVoidSuits', 'lastTrickWinner',
    'winnerTeam', 'ledSuit', 'ruleset', 'shuffleAlgorithmId', 'shuffleCommitment',
    'cutIndex', 'dealPlanVersion', 'dealCursor'], 'seat snapshot');
  assert.ok(snapshot.yourSeat === seat, 'projection bound to authenticated seat');
  for (const key of ['phase', 'hakem', 'turn', 'trump', 'round', 'lastTrickWinner',
    'winnerTeam', 'ledSuit', 'cutIndex', 'dealCursor']) {
    assert.ok(Number.isSafeInteger(snapshot[key]), 'public snapshot scalar shape');
  }
  assert.ok(snapshot.ruleset === 'iranian-hokm-classic-v1' &&
    snapshot.shuffleAlgorithmId === 'E04-HKDF-SHA256-HMACCTR-RS-FY-v1' &&
    snapshot.dealPlanVersion === 'E04-DEAL-5-4-4-CCW-v1', 'public contract identifiers');
  validWireInts(snapshot.hand, ownCount, 0, 51, 'own cards');
  assert.ok(new Set(snapshot.hand).size === ownCount, 'own cards are unique');
  validWireInts(snapshot.handCounts, 4, 0, 13, 'public hand counts');
  // A failed follow-suit is visible to every player; the four masks contain
  // only those public suit observations and never another private hand.
  validWireInts(snapshot.observedVoidSuits, 4, 0, 15, 'public void observations');
  assert.ok(snapshot.handCounts[seat] === ownCount, 'own count agrees with public counts');
  validWireInts(snapshot.tricksWon, 2, 0, 13, 'public trick counts');
  validWireInts(snapshot.matchPoints, 2, 0, Number.MAX_SAFE_INTEGER, 'public match points');
  // Public played cards are permitted; no arbitrary nested fields are.
  for (const cards of [snapshot.trick, snapshot.lastTrick]) {
    assert.ok(Array.isArray(cards) && cards.length <= 4, 'public trick shape');
    for (const card of cards) {
      onlyWireKeys(card, ['seat', 'card'], 'public played card');
      assert.ok(Number.isInteger(card.seat) && card.seat >= 0 && card.seat < 4 &&
        Number.isInteger(card.card) && card.card >= 0 && card.card < 52, 'public card range');
    }
  }
  onlyWireKeys(payload.snapshotProof, ['stateVersion', 'signature'], 'seat snapshot proof');
  assert.ok(payload.snapshotProof.stateVersion === payload.stateVersion &&
    typeof payload.snapshotProof.signature === 'string' &&
    /^[0-9a-f]{64}$/.test(payload.snapshotProof.signature), 'seat proof shape and cursor');
  // Commitment is public; raw seed/nonce/deck order are never part of the schema.
  assert.ok(typeof snapshot.shuffleCommitment === 'string' &&
    /^[0-9a-f]{64}$/.test(snapshot.shuffleCommitment), 'commitment is a digest');
  assertDealPackets(payload, roomId, seat, snapshot, cursors);
  return snapshot.hand;
}
async function assertRoomRefusal(path, token, status) {
  const response = await fetch(base + path, {
    headers: token == null ? {} : { authorization: `Bearer ${token}` }
  });
  assert.equal(response.status, status, 'HTTP room access refusal');
  const content = await response.text();
  if (status === 401) {
    assert.ok(content.length === 0, 'unauthenticated room error has no payload');
  } else {
    let body;
    try { body = JSON.parse(content); }
    catch { throw new Error('room refusal is not valid JSON'); }
    onlyWireKeys(body, ['error'], 'room refusal');
    assert.ok(body.error === 'Not a room member', 'foreign room error is generic');
  }
}
async function assertWsRefusal(path, token, status) {
  let socket;
  let error;
  try { socket = await connectRoom(base, path, token); }
  catch (caught) { error = caught; }
  finally { socket?.close(); }
  assert.ok(error?.statusCode === status && error?.bodyBytes === 0,
    'WebSocket room handshake refused without payload');
}

const db = sql => {
  const cmd = spawnSync('docker', ['compose', 'exec', '-T', 'postgres', 'sh', '-c',
    'exec psql -X -Atq -U "$POSTGRES_USER" -d "$POSTGRES_DB" -c "$1"', 'sh', sql],
  { encoding: 'utf8' });
  assert.equal(cmd.status, 0, 'isolated PostgreSQL query failed');
  return cmd.stdout.trim();
};

const replay = matchId => {
  const cmd = spawnSync('docker', ['compose', 'exec', '-T', 'api',
    'dotnet', 'Hokmnameh.Api.dll', '--verify-replay', matchId], { encoding: 'utf8' });
  assert.equal(cmd.status, 0, 'isolated authority replay failed');
  return JSON.parse(cmd.stdout.trim());
};

const identities = [];
for (let i = 0; i < 4; i++) identities.push(await request('/api/v1/identity/guest', null, 'POST'));
const tokens = identities.map(x => x.accessToken);
const cutCreated = await request('/api/v2/rooms', tokens[0], 'POST', { mode: 'free' });
const cutRoom = cutCreated.room;
assert.equal(db(`SELECT state_version FROM match_room_checkpoints_v1 WHERE match_id='${cutRoom.id}'`), '0');
assert.equal(db(`SELECT count(*) FROM match_participants WHERE match_id='${cutRoom.id}'`), '1');
for (let seat = 1; seat < 4; seat++) {
  await request(`/api/v1/rooms/join/${cutRoom.code}`, tokens[seat], 'POST');
  assert.equal(db(`SELECT count(*) FROM match_participants WHERE match_id='${cutRoom.id}'`), String(seat + 1));
  assert.equal(db(`SELECT seat${seat} FROM match_room_checkpoints_v1 WHERE match_id='${cutRoom.id}'`),
    identities[seat].accountId);
}
const cutPath = `/api/v2/rooms/${cutRoom.id}/cut`;
const cutPending = await request(`/api/v1/rooms/${cutRoom.id}`, tokens[3]);
assert.equal(cutPending.room.cutPhase, 'CUT_PENDING');
assert.equal(cutPending.cutStateVersion, 0);
assert.equal(cutPending.isYourCut, true);
assert.equal(cutPending.game, null);
assertSeatProjection(cutPending, cutRoom.id, 3, null);
assert.equal(db(`SELECT state_version FROM match_room_checkpoints_v1 WHERE match_id='${cutRoom.id}'`), '0');
const cutCommand = { cutIndex: 17, actionId: randomUUID(), stateVersion: cutPending.cutStateVersion };
async function expectCutError(token, body, status, code) {
  const response = await fetch(base + cutPath, { method: 'POST',
    headers: { authorization: `Bearer ${token}`, 'content-type': 'application/json' },
    body: JSON.stringify(body) });
  assert.equal(response.status, status);
  assert.match(response.headers.get('content-type') ?? '', /application\/problem\+json/);
  assert.equal((await response.json()).code, code);
}
await expectCutError(tokens[0], cutCommand, 403, 'wrong_cutter');
await expectCutError(tokens[3], { ...cutCommand, stateVersion: 999 }, 409, 'stale_cut_state');
const concurrent = await Promise.all([0, 1].map(() => fetch(base + cutPath, {
  method: 'POST', headers: { authorization: `Bearer ${tokens[3]}`, 'content-type': 'application/json' },
  body: JSON.stringify(cutCommand)
})));
assert.deepEqual(concurrent.map(x => x.status), [200, 200]);
assert.equal(concurrent.filter(x => x.headers.get('x-hokm-command-replayed') === 'true').length, 1);
const acceptedCut = await concurrent.find(x => x.headers.get('x-hokm-command-replayed') === null).json();
assert.equal(acceptedCut.game.cutIndex, 17);
assert.equal(acceptedCut.game.phase, 1);
assert.equal(acceptedCut.game.dealCursor, 20);
await expectCutError(tokens[3], { ...cutCommand, cutIndex: 18 }, 409, 'duplicate_cut_action');
const otherCutState = await request(`/api/v1/rooms/${cutRoom.id}`, tokens[1]);
assert.equal(otherCutState.game.hand.length, 5);
assert.equal(JSON.stringify(otherCutState).toLowerCase().includes('seed'), false);
const initialCutterHand = assertSeatProjection(acceptedCut, cutRoom.id, 3, 5, false, [20]);
const initialOtherHand = assertSeatProjection(otherCutState, cutRoom.id, 1, 5, false, [20]);
assert.ok(initialOtherHand.every(card => !initialCutterHand.includes(card)),
  'initial deal responses expose disjoint own packets');
assert.equal(db(`SELECT count(*) FROM match_participants WHERE match_id='${cutRoom.id}'`), '4');
assert.equal(db(`SELECT count(*) FROM round_cut_actions_v1 WHERE match_id='${cutRoom.id}'`), '1');
assert.equal(db(`SELECT count(*) FROM round_proofs_v1 WHERE match_id='${cutRoom.id}'`), '1');
assert.equal(db(`SELECT state_version FROM match_room_checkpoints_v1 WHERE match_id='${cutRoom.id}'`), '3');
assert.equal(db(`SELECT string_agg(kind || ':' || coalesce(public_value::text,''),',' ORDER BY sequence)
 FROM match_events_v1 WHERE match_id='${cutRoom.id}'`),
 'cut-selected:17,round-started:1,deal-initial:20');
assert.equal(replay(cutRoom.id).phase, acceptedCut.game.phase);
const stagedRoom = await request(`/api/v1/rooms/${cutRoom.id}/trump`, tokens[0], 'POST', { suit: 2 });
assert.equal(stagedRoom.game.dealCursor, 52);
assert.equal(stagedRoom.game.hand.length, 13);
assert.equal(db(`SELECT string_agg(kind || ':' || coalesce(public_value::text,''),',' ORDER BY sequence)
 FROM match_events_v1 WHERE match_id='${cutRoom.id}'`),
 'cut-selected:17,round-started:1,deal-initial:20,trump-staged:2,deal-second:36,deal-final:52');
assert.equal(replay(cutRoom.id).phase, stagedRoom.game.phase);
assert.equal(db(`SELECT state_version FROM match_room_checkpoints_v1 WHERE match_id='${cutRoom.id}'`),
  String(stagedRoom.stateVersion));
// Read every fully dealt seat through its actual HTTP bearer. Deliberate
// query claims must not override the authenticated seat or route room.
const roomReadPath = `/api/v1/rooms/${cutRoom.id}`;
const wsPath = `/ws/rooms/${cutRoom.id}`;
const fullHands = [assertSeatProjection(stagedRoom, cutRoom.id, 0, 13, false, [36, 52])];
for (let seat = 1; seat < 4; seat++) {
  const otherSeatClaim = (seat + 1) % 4;
  const claimed = await request(roomReadPath +
    `?seat=${otherSeatClaim}&accountId=${identities[otherSeatClaim].accountId}`, tokens[seat]);
  fullHands.push(assertSeatProjection(claimed, cutRoom.id, seat, 13, false, [36, 52]));
}
assert.ok(new Set(fullHands.flat()).size === 52, 'four HTTP final hands are disjoint');

const ws0 = await connectRoom(base, wsPath + `?seat=3&accountId=${identities[3].accountId}`, tokens[0]);
const firstPush = await ws0.read();
const ws1 = await connectRoom(base, wsPath, tokens[1]);
const partnerPush = await ws1.read();
assert.equal((await ws0.read()).stateVersion, firstPush.stateVersion);
assert.equal(firstPush.type, 'state');
assert.equal(firstPush.stateVersion, stagedRoom.stateVersion);
assert.equal(firstPush.state.yourSeat, 0);
assert.equal(partnerPush.state.yourSeat, 1);
assert.equal(partnerPush.stateVersion, firstPush.stateVersion);
assert.equal(partnerPush.state.hand.filter(card => firstPush.state.hand.includes(card)).length, 0);
const wsOwn = assertSeatProjection(firstPush, cutRoom.id, 0, 13, true, [36, 52]);
const wsPartner = assertSeatProjection(partnerPush, cutRoom.id, 1, 13, true, [36, 52]);
assert.ok(firstPush.privateRoundDeals.every((packet, i) =>
  packet.metadata.eventId === stagedRoom.privateRoundDeals[i].metadata.eventId),
  'same seat replay across HTTP and WebSocket preserves private delivery IDs');
assert.ok(wsOwn.every(card => fullHands[0].includes(card)) &&
  wsPartner.every(card => fullHands[1].includes(card)),
  'WebSocket hand agrees with authenticated HTTP hand');
assert.equal(JSON.stringify(firstPush).toLowerCase().includes('seed'), false);
ws0.send({ type: 'ack', stateVersion: firstPush.stateVersion });
ws0.send({ type: 'ping', seat: 3, accountId: identities[3].accountId });
const spoofedPong = await ws0.read();
onlyWireKeys(spoofedPong, ['type'], 'WebSocket control response');
assert.equal(spoofedPong.type, 'pong');
const versionedPlayPath = `/api/v2/rooms/${cutRoom.id}/play`;
const versionBeforePlay = stagedRoom.stateVersion;
const lead = { card: stagedRoom.game.hand[0], actionId: randomUUID(), stateVersion: versionBeforePlay };
const otherSeat = await request(`/api/v1/rooms/${cutRoom.id}`, tokens[1]);
const rival = { card: otherSeat.game.hand[0], actionId: randomUUID(), stateVersion: versionBeforePlay };
const sendMove = (token, body) => fetch(base + versionedPlayPath, { method: 'POST',
  headers: { authorization: `Bearer ${token}`, 'content-type': 'application/json' },
  body: JSON.stringify(body) });
const [acceptedLead, racingSeat] = await Promise.all([
  sendMove(tokens[0], lead), sendMove(tokens[1], rival)
]);
assert.equal(acceptedLead.status, 200);
assert.ok([400, 409].includes(racingSeat.status));
assert.equal((await acceptedLead.json()).stateVersion, versionBeforePlay + 1);
const repeated = await sendMove(tokens[0], lead);
assert.equal(repeated.status, 409);
assert.equal((await repeated.json()).code, 'duplicate_action');
const staleMove = await sendMove(tokens[1], { ...rival, actionId: randomUUID() });
assert.equal(staleMove.status, 409);
assert.equal((await staleMove.json()).code, 'stale_state');
assert.equal(db(`SELECT count(*) FROM match_events_v1 WHERE match_id='${cutRoom.id}' AND kind='card-played'`), '1');
assert.equal(db(`SELECT state_version FROM match_room_checkpoints_v1 WHERE match_id='${cutRoom.id}'`),
  String(versionBeforePlay + 1));
assert.equal((await ws0.read()).stateVersion, versionBeforePlay + 1);
assert.equal((await ws1.read()).stateVersion, versionBeforePlay + 1);
ws0.close(); ws1.close();
const resumedWs = await connectRoom(base, wsPath, tokens[0]);
const resumedState = await resumedWs.read();
assert.equal(resumedState.state.yourSeat, 0);
assert.equal(resumedState.stateVersion, versionBeforePlay + 1);
assert.equal(resumedState.state.hand.length, 12);
resumedWs.close();
assertSeatProjection(resumedState, cutRoom.id, 0, 12, true);

 // S04-W02-T02: the Unity resume read uses the previous high-water cursor,
 // which is not an authorization token. Compare the current private snapshot
 // with the reconnected seat's WebSocket delivery, not a cached old snapshot.
const resumeBase = `/api/v1/rooms/${cutRoom.id}`;
const httpResume = await request(resumeBase + '?afterStateVersion=' + versionBeforePlay, tokens[0]);
assertSeatProjection(httpResume, cutRoom.id, 0, 12);
assert.equal(httpResume.stateVersion,resumedState.stateVersion);
assert.deepEqual(httpResume.game.hand,resumedState.state.hand);
const peerResume = await request(resumeBase + '?afterStateVersion=' + versionBeforePlay,tokens[1]);
assertSeatProjection(peerResume,cutRoom.id,1,13);
assert.equal(peerResume.stateVersion,httpResume.stateVersion);
assert.ok(peerResume.game.hand.every(card => !httpResume.game.hand.includes(card)),
  'resume cursor never changes authenticated private seat');
async function resumeRejected(url,token,status,code) {
  const result=await fetch(base+url,{headers:token?{authorization:`Bearer ${token}`}:{}});
  assert.equal(result.status,status,'resume refusal status');
  if (status===401) { assert.equal(await result.text(),''); return; }
  const body=await result.json();
  assert.equal(body.code,code,'typed resume refusal');
  assert.ok(!('game' in body) && !('state' in body) && !('privateRoundDeals' in body),
    'resume refusal does not return private state');
}
await resumeRejected(resumeBase+'?afterStateVersion='+ (httpResume.stateVersion+1),tokens[0],409,'resume_cursor_ahead');
await resumeRejected(resumeBase+'?afterStateVersion=-2',tokens[0],400,'invalid_resume_cursor');
await resumeRejected(resumeBase+'?afterStateVersion='+versionBeforePlay,null,401);

// Use a separate synthetic guest with a private practice hand. This permits
// cross-room tests in both directions and a revoked bearer that once owned
// the requested room, rather than revoking an already unauthorized identity.
const foreign = await request('/api/v1/identity/guest', null, 'POST');
// S03-W03-T01: synthetic client follows the actual guest -> profile -> practice
// request sequence with no phone or SMS and uses a published starter avatar.
const starterCatalog = await request('/api/v1/catalog/cosmetics', null);
const starterChoices = starterCatalog.items.filter(item => item.kind === 'avatar' && item.starterSelectable);
assert.deepEqual(starterChoices.map(item => item.id), Array.from({length:8},(_,i) => 'avatar-' + String(i+1).padStart(2,'0')));
const starterProfileResponse = await fetch(base + '/api/v1/profile', {
  headers: { authorization: `Bearer ${foreign.accessToken}` }
});
assert.equal(starterProfileResponse.status, 200);
const starterProfile = await starterProfileResponse.json();
assert.equal(starterProfile.accountId, foreign.accountId);
assert.equal(starterProfile.avatarId, 'avatar-01');
const quickName = 'تمرین-' + randomUUID().slice(0,8);
const pickedAvatar = starterChoices[6].id;
const savedStarter = await fetch(base + '/api/v1/profile', {
  method: 'PUT', headers: { authorization: `Bearer ${foreign.accessToken}`, 'content-type': 'application/json',
    'if-match': starterProfileResponse.headers.get('etag') },
  body: JSON.stringify({ nickname: quickName, avatarId: pickedAvatar })
});
assert.equal(savedStarter.status, 200);
const starterSaved = await savedStarter.json();
assert.equal(starterSaved.nickname, quickName);
assert.equal(starterSaved.avatarId, pickedAvatar);
assert.equal(starterSaved.accountId, foreign.accountId);
assert.equal(db(`SELECT is_guest AND phone_e164 IS NULL FROM accounts WHERE id='${foreign.accountId}'`), 't');
const foreignRoom = (await request('/api/v1/rooms', foreign.accessToken, 'POST', { mode: 'practice' })).room;
const foreignRead = `/api/v1/rooms/${foreignRoom.id}`;
const foreignWs = `/ws/rooms/${foreignRoom.id}`;
const quickPractice = await request(foreignRead, foreign.accessToken);
assertSeatProjection(quickPractice, foreignRoom.id, 0, 5);
assert.deepEqual(quickPractice.seatControls, ['human','practice-bot','practice-bot','practice-bot']);
assert.equal(quickPractice.room.mode, 'practice');
assert.equal(quickPractice.room.started, true);
console.log('PASS: S03-W03-T01 guest selects published avatar and nickname, then starts one-human three-bot practice without registration');
const forgedBearer = '0'.repeat(43);
for (const badToken of [null, forgedBearer]) {
  await assertRoomRefusal(roomReadPath, badToken, 401);
  await assertWsRefusal(wsPath, badToken, 401);
}
await resumeRejected(resumeBase+'?afterStateVersion='+versionBeforePlay,foreign.accessToken,403,'resume_not_member');
await assertRoomRefusal(roomReadPath, foreign.accessToken, 400);
await assertWsRefusal(wsPath, foreign.accessToken, 403);
await assertRoomRefusal(foreignRead, tokens[0], 400);
await assertWsRefusal(foreignWs, tokens[0], 403);
const foreignLogout = await fetch(base + '/api/v1/identity/logout', {
  method: 'POST', headers: { authorization: `Bearer ${foreign.accessToken}` }
});
assert.equal(foreignLogout.status, 204, 'synthetic room owner logged out');
await assertRoomRefusal(foreignRead, foreign.accessToken, 401);
await assertWsRefusal(foreignWs, foreign.accessToken, 401);
await resumeRejected(foreignRead+'?afterStateVersion=0',foreign.accessToken,401);
console.log('PASS: S04-W02-T02 cursor resume returns current private original seat; rejects future cursor, invalid cursor, foreign or revoked bearer');
console.log('PASS: S02-W07-T04 wire privacy rejects absent, forged, foreign and revoked fresh room access; seat spoof ignored; private hands and secret fields isolated');
// Reproduce a legacy partial join in which the seat predates its checkpoint.
// Recovery must quarantine the inconsistent roster after restart.
const interruptedJoin = (await request('/api/v1/rooms', tokens[0], 'POST', { mode: 'free' })).room;
db(`INSERT INTO match_participants(match_id,account_id,seat)
 VALUES ('${interruptedJoin.id}','${identities[1].accountId}',1)`);
assert.equal(db(`SELECT count(*) FROM match_participants WHERE match_id='${interruptedJoin.id}'`), '2');
assert.equal(db(`SELECT seat1 IS NULL FROM match_room_checkpoints_v1 WHERE match_id='${interruptedJoin.id}'`), 't');
// A fresh test API process starts the long V1 round with its own rate window.
// S04-W03-T03: retain durable seat control across worker-process loss.
// All accounts and rooms in this script are isolated CI-generated fixtures.
const explicitLeaveId = randomUUID();
const leavePath = `/api/v2/rooms/${cutRoom.id}/leave`;
const leaveReceipt = await request(leavePath, tokens[0], 'POST',
  { actionId: explicitLeaveId, controlEpoch: 0 });
assert.equal(leaveReceipt.yourControl, 'replacement-bot');
assert.equal(leaveReceipt.controlEpoch, 1);
assert.equal(db(`SELECT count(*) FROM match_events_v1 WHERE match_id='${cutRoom.id}'
  AND action_id='${explicitLeaveId}' AND kind='seat-abandoned'`), '1');

// Use a real ungraceful API/container stop only inside the disposable CI project.
// For manual invocations retain the existing graceful local restart.
if (process.env.CI === 'true') {
  const workerCrash = spawnSync('docker', ['compose', 'kill', '-s', 'SIGKILL', 'api'], { encoding: 'utf8' });
  assert.equal(workerCrash.status, 0, 'isolated worker crash injection failed');
}
const splitRestart = spawnSync('docker', process.env.CI === 'true'
  ? ['compose', 'up', '-d', 'api'] : ['compose', 'restart', 'api'], { encoding: 'utf8' });
assert.equal(splitRestart.status, 0, 'isolated V2/V1 split restart failed');
let splitReady = false;
for (let attempt = 0; attempt < 30; attempt++) {
  try { splitReady = (await fetch(base + '/health/ready')).ok; } catch { /* container starting */ }
  if (splitReady) break;
  await new Promise(resolve => setTimeout(resolve, 200));
}
assert.ok(splitReady, 'API did not recover before V1 round');
const interruptedLookup = await fetch(base + `/api/v1/rooms/${interruptedJoin.id}`, {
  headers: { authorization: `Bearer ${tokens[0]}` }
});
assert.equal(interruptedLookup.status, 404, 'inconsistent durable seat roster was exposed after restart');
const restoredCut = await request(`/api/v1/rooms/${cutRoom.id}`, tokens[0]);
assert.equal(restoredCut.stateVersion, leaveReceipt.stateVersion);
assert.equal(restoredCut.yourControl, 'replacement-bot');
assert.equal(restoredCut.controlEpoch, 1);
assert.equal(restoredCut.isYourTurn, false);
assert.equal(db(`SELECT count(*) FROM match_events_v1 WHERE match_id='${cutRoom.id}'
  AND action_id='${explicitLeaveId}' AND kind='seat-abandoned'`), '1');
const reclaimPath = `/api/v2/rooms/${cutRoom.id}/reclaim`;
const reclaimCommand = { actionId: randomUUID(), controlEpoch: 1 };
const reclaimReceipt = await request(reclaimPath, tokens[0], 'POST', reclaimCommand);
assert.equal(reclaimReceipt.yourControl, 'human');
assert.equal(reclaimReceipt.controlEpoch, 2);
assert.equal((await request(reclaimPath, tokens[0], 'POST', reclaimCommand)).controlEpoch, 2);
assert.equal(db(`SELECT count(*) FROM match_events_v1 WHERE match_id='${cutRoom.id}'
  AND action_id='${reclaimCommand.actionId}' AND kind='seat-reclaimed'`), '1');
assert.equal(restoredCut.game.hand.length, 12);
assert.equal(restoredCut.game.cutIndex, 17);
assert.equal((await request(`/api/v1/rooms/${cutRoom.id}`, tokens[1])).game.hand
  .filter(card => restoredCut.game.hand.includes(card)).length, 0);
const repeatedAfterRestart = await sendMove(tokens[0], lead);
assert.equal(repeatedAfterRestart.status, 409);
assert.equal((await repeatedAfterRestart.json()).code, 'duplicate_action');
const restoredWs = await connectRoom(base, wsPath, tokens[0]);
assert.equal((await restoredWs.read()).stateVersion, reclaimReceipt.stateVersion);
restoredWs.close();
console.log('PASS: cut room resumed after API restart with private seat, version and action history');
console.log('PASS: S04-W03-T03 durable replacement control recovered after process loss; idempotent human reclaim');
const created = await request('/api/v1/rooms', tokens[0], 'POST', { mode: 'free' });
const room = created.room;
assert.match(room.id, /^[0-9a-f-]{36}$/i);
for (let seat = 1; seat < 4; seat++) {
  const joined = await request(`/api/v1/rooms/join/${room.code}`, tokens[seat], 'POST');
  assert.equal(joined.seat, seat);
}
let state = await request(`/api/v1/rooms/${room.id}`, tokens[0]);
assert.equal(state.game.phase, 1);
assert.equal(state.game.hand.length, 5);
assert.equal(state.game.shuffleCommitment.length, 64);
let recovered = replay(room.id);
assert.equal(recovered.phase, state.game.phase);
assert.equal(recovered.commitment, state.game.shuffleCommitment);
state = await request(`/api/v1/rooms/${room.id}/trump`, tokens[0], 'POST',
  { suit: Math.floor(state.game.hand[0] / 13) });
let moves = 0;
while (state.game.phase === 2 && moves < 52) {
  const seat = state.game.turn;
  const player = await request(`/api/v1/rooms/${room.id}`, tokens[seat]);
  const hand = player.game.hand;
  const led = player.game.ledSuit;
  const legal = led < 0 ? hand : hand.filter(card => Math.floor(card / 13) === led);
  state = await request(`/api/v1/rooms/${room.id}/play`, tokens[seat], 'POST',
    { card: (legal.length ? legal : hand)[0] });
  moves++;
}
assert.ok(moves >= 28 && (state.game.phase === 0 || state.game.phase === 3));
// The ticker may start round 2 immediately after the round-closed response.
// Compare two fresh reads of the same authority, retrying only the boundary race.
let matchingLiveState = false;
for (let attempt = 0; attempt < 4; attempt++) {
  recovered = replay(room.id);
  const live = (await request(`/api/v1/rooms/${room.id}`, tokens[0])).game;
  matchingLiveState = recovered.phase === live.phase && recovered.round === live.round &&
    recovered.commitment === live.shuffleCommitment &&
    JSON.stringify(recovered.score) === JSON.stringify(live.matchPoints);
  if (matchingLiveState) break;
}
assert.ok(matchingLiveState, 'replay and live room must converge at a stable boundary');
assert.equal(recovered.closedRounds, 1);

assert.equal(db(`SELECT count(*) FROM match_participants WHERE match_id='${room.id}'`), '4');
const closeAward = db(`SELECT r.winning_team,a.amount,a.policy_version,a.policy_day,
  (SELECT count(*) FROM xp_awards_v1 WHERE match_id='${room.id}')
  FROM round_results_v1 r JOIN xp_awards_v1 a
    ON a.match_id=r.match_id AND a.event_sequence=r.event_sequence
  WHERE r.match_id='${room.id}' AND a.account_id='${identities[0].accountId}'`).split('|');
assert.equal(closeAward.length, 5);
assert.equal(Number(closeAward[1]), Number(closeAward[0]) === 0 ? 18 : 12);
assert.equal(closeAward[2], '1');
assert.equal(Number(closeAward[4]), 4);
const xpMatch = randomUUID();
db(`INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at)
 VALUES ('${xpMatch}','iranian-hokm-classic-v1','practice',now());
 INSERT INTO match_participants(match_id,account_id,seat) VALUES ('${xpMatch}','${identities[0].accountId}',0);
 INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,happened_at,state_version,kind,public_value)
 VALUES ('${xpMatch}',1,'${randomUUID()}',-1,'iranian-hokm-classic-v1',now(),1,'round-closed',1);
 INSERT INTO xp_awards_v1(match_id,event_sequence,account_id,amount)
 VALUES ('${xpMatch}',1,'${identities[0].accountId}',10) ON CONFLICT DO NOTHING;
 INSERT INTO xp_awards_v1(match_id,event_sequence,account_id,amount)
 VALUES ('${xpMatch}',1,'${identities[0].accountId}',10) ON CONFLICT DO NOTHING;`);
assert.equal(db(`SELECT count(*) FROM xp_awards_v1 WHERE match_id='${xpMatch}'`), '1');
const rejectedAward = spawnSync('docker', ['compose', 'exec', '-T', 'postgres', 'sh', '-c',
  'exec psql -X -v ON_ERROR_STOP=1 -Atq -U "$POSTGRES_USER" -d "$POSTGRES_DB" -c "$1"',
  'sh', `INSERT INTO xp_awards_v1(match_id,event_sequence,account_id,amount)
    VALUES ('${xpMatch}',1,'${identities[1].accountId}',10)`], { encoding: 'utf8' });
assert.notEqual(rejectedAward.status, 0, 'nonparticipant must never receive XP');
const id = room.id;
const rows = db(`SELECT r.audit_sequence,(SELECT count(*) FROM match_events_v1 e WHERE e.match_id=r.id),
  (SELECT count(*) FROM match_events_v1 e WHERE e.match_id=r.id AND e.kind='round-closed'),
  encode(p.encryption_nonce,'hex'),encode(p.ciphertext,'hex'),encode(p.auth_tag,'hex'),
  p.commitment_hex,p.cut_index
  FROM recorded_matches r JOIN round_proofs_v1 p ON p.match_id=r.id AND p.round_number=1
  WHERE r.id='${id}'`).split('|');
assert.equal(rows.length, 8);
assert.equal(Number(rows[0]), Number(rows[1]));
assert.equal(Number(rows[2]), 1);
assert.equal(rows[6].trim(), state.game.shuffleCommitment);
assert.ok(Number(rows[7]) >= 1 && Number(rows[7]) <= 51);
const keyText = readFileSync('.env', 'utf8').split('\n').find(x => x.startsWith('HOKM_AUDIT_KEY_BASE64='));
assert.ok(keyText);
const key = Buffer.from(keyText.split('=').slice(1).join('='), 'base64');
assert.equal(key.length, 32);
const cipher = Buffer.from(rows[4], 'hex');
const decipher = createDecipheriv('aes-256-gcm', key, Buffer.from(rows[3], 'hex'));
decipher.setAAD(Buffer.from(`HOKM-E04-PROOF-v1\0${id.replaceAll('-', '')}:1:${rows[6].trim()}`));
decipher.setAuthTag(Buffer.from(rows[5], 'hex'));
const proof = Buffer.concat([decipher.update(cipher), decipher.final()]);
assert.equal(proof.length, 48);
assert.notDeepEqual(proof, cipher);
const u16 = n => { const b = Buffer.alloc(2); b.writeUInt16BE(n); return b; };
const u64 = n => { const b = Buffer.alloc(8); b.writeBigUInt64BE(BigInt(n)); return b; };
const ruleset = Buffer.from('iranian-hokm-classic-v1');
const algorithm = Buffer.from('E04-HKDF-SHA256-HMACCTR-RS-FY-v1');
const context = Buffer.concat([Buffer.from('HOKM-E04-CONTEXT\0'), Buffer.from([1]),
  Buffer.from(id.replaceAll('-', ''), 'hex'), u64(1), u16(ruleset.length), ruleset,
  u16(algorithm.length), algorithm]);
const recomputed = createHash('sha256').update(Buffer.concat([
  Buffer.from('hokmnameh/e04/commit/v1\0'), context, proof.subarray(32), proof.subarray(0, 32)
])).digest('hex');
assert.equal(recomputed, rows[6].trim());
proof.fill(0); key.fill(0);
// Isolate identity checks from the many game commands within the same IP rate window.
const restart = spawnSync('docker', ['compose', 'restart', 'api'], { encoding: 'utf8' });
assert.equal(restart.status, 0, 'isolated API restart failed');
let ready = false;
for (let attempt = 0; attempt < 30; attempt++) {
  try { ready = (await fetch(base + '/health/ready')).ok; } catch { /* container starting */ }
  if (ready) break;
  await new Promise(resolve => setTimeout(resolve, 200));
}
assert.ok(ready, 'API did not recover after isolated restart');
const initialProgress = await request('/api/v1/profile/progress', tokens[0]);
assert.equal(initialProgress.accountId, identities[0].accountId);
assert.equal(initialProgress.xp, Number(closeAward[1]));
assert.equal(initialProgress.level, 1);
assert.equal(db(`SELECT base_xp||':'||win_xp||':'||daily_mode_cap FROM xp_policy_modes_v1
  WHERE version=1 AND game_mode='practice' AND enabled`), '8:4:120');
assert.equal(db(`SELECT cumulative_xp FROM level_thresholds_v1 WHERE version=1 AND level=8`), '1750');
assert.equal(db(`SELECT enabled FROM xp_policy_modes_v1 WHERE version=1 AND game_mode='ranked'`), 'f');
const profileResponse = await fetch(base + '/api/v1/profile', {
  headers: { authorization: `Bearer ${tokens[0]}` }
});
assert.equal(profileResponse.status, 200);
const original = await profileResponse.json();
assert.equal(original.avatarId, 'avatar-01');
const etag = profileResponse.headers.get('etag');
assert.equal(etag, '"1:1"');
const change = await fetch(base + '/api/v1/profile', {
  method: 'PUT', headers: { authorization: `Bearer ${tokens[0]}`, 'content-type': 'application/json',
    'if-match': etag }, body: JSON.stringify({ nickname: 'بازیکن نو', avatarId: 'avatar-03' })
});
assert.equal(change.status, 200);
assert.equal(change.headers.get('etag'), '"2:2"');
assert.equal((await change.json()).nickname, 'بازیکن نو');
const field = async name => {
  const response = await fetch(base + '/api/v1/profile/' + name,
    { headers: { authorization: `Bearer ${tokens[0]}` } });
  assert.equal(response.status, 200);
  return { tag: response.headers.get('etag'), value: await response.json() };
};
assert.equal((await field('nickname')).tag, '"2"');
assert.equal((await field('avatar')).value.avatarId, 'avatar-03');
assert.deepEqual((await field('reputation')).value, { score: 0, version: 1 });
assert.deepEqual((await field('league')).value, { leagueId: null, version: 1 });
const nicknameOnly = await fetch(base + '/api/v1/profile/nickname', {
  method: 'PUT', headers: { authorization: `Bearer ${tokens[0]}`, 'content-type': 'application/json',
    'if-match': '"2"' }, body: JSON.stringify({ nickname: 'بازیکن تازه' })
});
assert.equal(nicknameOnly.status, 200);
assert.equal(nicknameOnly.headers.get('etag'), '"3"');
assert.equal((await field('avatar')).tag, '"2"', 'nickname may not change avatar version');
const avatarOnly = await fetch(base + '/api/v1/profile/avatar', {
  method: 'PUT', headers: { authorization: `Bearer ${tokens[0]}`, 'content-type': 'application/json',
    'if-match': '"2"' }, body: JSON.stringify({ avatarId: 'avatar-07' })
});
assert.equal(avatarOnly.status, 200);
assert.equal(avatarOnly.headers.get('etag'), '"3"');
assert.equal((await field('nickname')).tag, '"3"', 'avatar may not change nickname version');
assert.deepEqual((await field('reputation')).value, { score: 0, version: 1 });
assert.deepEqual((await field('league')).value, { leagueId: null, version: 1 });
const stale = await fetch(base + '/api/v1/profile', {
  method: 'PUT', headers: { authorization: `Bearer ${tokens[0]}`, 'content-type': 'application/json',
    'if-match': etag }, body: JSON.stringify({ nickname: 'stale', avatarId: 'avatar-04' })
});
assert.equal(stale.status, 412);
assert.equal(db(`SELECT nickname FROM profiles WHERE account_id='${identities[0].accountId}'`), 'بازیکن تازه');
const temporary = await request('/api/v1/identity/guest', null, 'POST');
const signedOut = await fetch(base + '/api/v1/identity/logout', {
  method: 'POST', headers: { authorization: `Bearer ${temporary.accessToken}` }
});
assert.equal(signedOut.status, 204);
const revoked = await fetch(base + '/api/v1/identity/me', {
  headers: { authorization: `Bearer ${temporary.accessToken}` }
});
assert.equal(revoked.status, 401);
assert.equal(db(`SELECT revoked_reason FROM auth_sessions WHERE account_id='${temporary.accountId}'`), 'user-logout');
console.log(JSON.stringify({ work: 'S02-W03/S02-W04', eventCount: Number(rows[1]),
  moves, encryptedProof: true, closedRoundVerified: true, replayVerified: true, status: 'PASS' }));

// Academy: a free-game result or a practice XP row alone cannot unlock the starter credit.
const academyPath = '/api/v1/academy/progress';
const claimPath = '/api/v1/academy/starter-credit/claim';
const academyBefore = await request(academyPath, tokens[0]);
assert.equal(academyBefore.completedRounds, 0);
assert.equal(academyBefore.starterClaimed, false);
assert.equal((await fetch(base + claimPath, { method: 'POST' })).status, 401);
assert.equal((await fetch(base + claimPath, { method: 'POST', headers: { authorization: `Bearer ${tokens[0]}` } })).status, 409);
// Use the isolated, audited practice fixture above; first emulate an ineligible round,
// then a second, eligible human round in the same practice match.
db(`INSERT INTO round_results_v1(match_id,event_sequence,winning_team,eligible_seats)
 VALUES ('${xpMatch}',1,0,0);
 INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,happened_at,state_version,kind,public_value)
 VALUES ('${xpMatch}',2,'${randomUUID()}',-1,'iranian-hokm-classic-v1',now(),2,'round-closed',2);
 INSERT INTO round_results_v1(match_id,event_sequence,winning_team,eligible_seats)
 VALUES ('${xpMatch}',2,0,1);`);
const ineligibleCredit = spawnSync('docker', ['compose', 'exec', '-T', 'postgres', 'sh', '-c',
  'exec psql -X -v ON_ERROR_STOP=1 -Atq -U "$POSTGRES_USER" -d "$POSTGRES_DB" -c "$1"',
  'sh', `INSERT INTO academy_starter_credits_v1(account_id,match_id,event_sequence)
 VALUES ('${identities[0].accountId}','${xpMatch}',1)`], {encoding:'utf8'});
assert.notEqual(ineligibleCredit.status,0,'DB must reject a starter credit for an ineligible seat');
const unlocked = await request(academyPath,tokens[0]);
assert.equal(unlocked.completedRounds, 1);
assert.equal(unlocked.practiceXp, 10);
const claims = await Promise.all(Array.from({length:4}, () => request(claimPath,tokens[0],'POST')));
assert.ok(claims.every(x => x.starterClaimed && x.starterCredit === 200));
assert.equal(db(`SELECT count(*)||':'||sum(amount) FROM academy_starter_credits_v1 WHERE account_id='${identities[0].accountId}'`),'1:200');
db(`INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,happened_at,state_version,kind,public_value)
 VALUES ('${xpMatch}',3,'${randomUUID()}',-1,'iranian-hokm-classic-v1',now(),3,'round-closed',3);
 INSERT INTO round_results_v1(match_id,event_sequence,winning_team,eligible_seats)
 VALUES ('${xpMatch}',3,1,1);`);
const repeatCredit = await request(claimPath,tokens[0],'POST');
assert.equal(repeatCredit.completedRounds,2);
assert.equal(repeatCredit.starterCredit,200);
assert.equal(db(`SELECT count(*) FROM academy_starter_credits_v1 WHERE account_id='${identities[0].accountId}'`),'1');
assert.equal((await request(academyPath,tokens[1])).completedRounds,0);
assert.equal((await request('/api/v1/profile/progress',tokens[0])).xp,initialProgress.xp);
console.log('PASS: academy starter eligibility, account isolation, concurrent claim idempotency and zero repeat coins');
