import { createHash, createPublicKey, verify } from 'node:crypto';
import { createReadStream, openSync, closeSync, readSync, fstatSync, statSync, constants } from 'node:fs';

import { parseUniqueEvidenceJson } from './strict-evidence-json.mjs';

const SIGNATURE_BYTES = 64;
const MAX_ANDROID_ARTIFACT_BYTES = 1024 ** 3;
const HOUR = 60 * 60 * 1000;

class GateError extends Error {}

function require(ok, reason) {
  if (!ok) throw new GateError(reason);
}

function keys(value, expected, reason) {
  require(value !== null && typeof value === 'object' && !Array.isArray(value) &&
    Object.keys(value).length === expected.length &&
    expected.every(name => Object.hasOwn(value, name)), reason);
}

const sha256 = value => typeof value === 'string' && /^[0-9a-f]{64}$/.test(value);
const integer = (value, min, max) => Number.isSafeInteger(value) && value >= min && value <= max;
const hashBytes = bytes => createHash('sha256').update(bytes).digest('hex');

function readBounded(path, maxLength) {
  // Read only regular, bounded files. O_NONBLOCK avoids waiting on a changed
  // target such as a FIFO after the operator supplied the input path.
  require(statSync(path).isFile(), 'input_not_regular_file');
  const fd = openSync(path, constants.O_RDONLY | (constants.O_NONBLOCK ?? 0));
  try {
    const meta = fstatSync(fd);
    require(meta.isFile() && meta.size > 0 && meta.size <= maxLength, 'input_size');
    const data = Buffer.alloc(maxLength + 1);
    let count = 0;
    while (count < data.length) {
      const chunk = readSync(fd, data, count, data.length - count, null);
      if (chunk === 0) break;
      count += chunk;
    }
    const after = fstatSync(fd);
    require(count === meta.size && count <= maxLength && after.size === meta.size &&
      after.mtimeMs === meta.mtimeMs && after.ctimeMs === meta.ctimeMs, 'input_changed');
    return data.subarray(0, count);
  } finally {
    closeSync(fd);
  }
}

function readPublicKey(value) {
  require(typeof value === 'string' && value.length <= 1024 &&
    /^-----BEGIN PUBLIC KEY-----\r?\n[A-Za-z0-9+/=\r\n]{44,100}-----END PUBLIC KEY-----\s*$/.test(value),
  'key_not_public_pem');
  const key = createPublicKey(value);
  require(key.type === 'public' && key.asymmetricKeyType === 'ed25519', 'key_not_ed25519');
  return key;
}

function verifyDocument(path, signaturePath, key, name, maxLength) {
  const bytes = readBounded(path, maxLength);
  const signature = readBounded(signaturePath, SIGNATURE_BYTES);
  require(signature.length === SIGNATURE_BYTES && verify(null, bytes, key, signature), name + '_signature');
  let document;
  try { document = parseUniqueEvidenceJson(new TextDecoder('utf-8', { fatal: true }).decode(bytes)); }
  catch (error) {
    if (error?.message === 'duplicate_json_key' || error?.message === 'json_depth')
      throw new GateError(name + '_' + error.message);
    throw new GateError(name + '_invalid_json');
  }
  return { document, digest: hashBytes(bytes) };
}

function utc(value, reason) {
  require(typeof value === 'string' && /^20\d{2}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$/.test(value), reason);
  const time = Date.parse(value);
  require(Number.isFinite(time) && new Date(time).toISOString() === value.replace('Z', '.000Z'), reason);
  return time;
}

function readPolicy(policy, rootKey, now) {
  keys(policy, ['schemaVersion', 'environment', 'validFrom', 'validUntil', 'unityEditor',
    'android', 'crash', 'maxEvidenceAgeHours', 'recovery', 'evidencePublicKeyPem'], 'policy_schema');
  require(policy.schemaVersion === 'hokmnameh-release-policy-v1' && policy.environment === 'production',
    'policy_environment');
  const start = utc(policy.validFrom, 'policy_start');
  const end = utc(policy.validUntil, 'policy_end');
  require(start <= now && now < end && end - start <= 366 * 24 * HOUR, 'policy_inactive');
  require(typeof policy.unityEditor === 'string' && /^\d{4}\.\d{1,2}\.\d{1,3}f\d{1,3}$/.test(policy.unityEditor),
    'policy_unity_version');
  require(integer(policy.maxEvidenceAgeHours, 1, 24 * 30), 'policy_evidence_age');

  keys(policy.android, ['applicationId', 'minVersionCode', 'minTargetApi', 'minDeviceApi'], 'android_policy_schema');
  require(typeof policy.android.applicationId === 'string' && policy.android.applicationId.length <= 128 &&
    /^[a-z][a-z0-9]*(\.[a-z][a-z0-9]*){2,7}$/.test(policy.android.applicationId) &&
    integer(policy.android.minVersionCode, 1, 2100000000) &&
    integer(policy.android.minTargetApi, 21, 100) && integer(policy.android.minDeviceApi, 21, policy.android.minTargetApi),
  'android_policy_values');

  keys(policy.crash, ['minWindowHours', 'minSessions', 'maxCrashRateBps'], 'crash_policy_schema');
  require(integer(policy.crash.minWindowHours, 1, 24 * 30) &&
    integer(policy.crash.minSessions, 1, 10000000) && integer(policy.crash.maxCrashRateBps, 0, 500),
  'crash_policy_values');

  keys(policy.recovery, ['maxRestoreSeconds', 'maxRecoveryPointSeconds'], 'recovery_policy_schema');
  require(integer(policy.recovery.maxRestoreSeconds, 1, 86400) &&
    integer(policy.recovery.maxRecoveryPointSeconds, 0, 7 * 86400), 'recovery_policy_values');

  const evidenceKey = readPublicKey(policy.evidencePublicKeyPem);
  require(!evidenceKey.export({ type: 'spki', format: 'der' }).equals(rootKey.export({ type: 'spki', format: 'der' })),
    'signing_roles_must_differ');
  return { start, end, evidenceKey };
}

async function hashArtifact(path) {
  require(statSync(path).isFile(), 'artifact_size');
  const fd = openSync(path, constants.O_RDONLY | (constants.O_NONBLOCK ?? 0));
  try {
    const meta = fstatSync(fd);
    require(meta.isFile() && meta.size > 0 && meta.size <= MAX_ANDROID_ARTIFACT_BYTES, 'artifact_size');
    let size = 0;
    const hash = createHash('sha256');
    const input = createReadStream(path, { fd, autoClose: false });
    for await (const chunk of input) {
      size += chunk.length;
      require(size <= MAX_ANDROID_ARTIFACT_BYTES, 'artifact_size');
      hash.update(chunk);
    }
    const after = fstatSync(fd);
    require(size === meta.size && after.size === meta.size && after.mtimeMs === meta.mtimeMs &&
      after.ctimeMs === meta.ctimeMs, 'artifact_changed_during_read');
    return hash.digest('hex');
  } finally {
    closeSync(fd);
  }
}

function validateEvidence(evidence, candidate, policy, interval, policyDigest, apkDigest, now) {
  keys(evidence, ['schemaVersion', 'candidateCommit', 'environment', 'policySha256', 'issuedAt',
    'android', 'crash', 'devices', 'security', 'recovery'], 'evidence_schema');
  require(evidence.schemaVersion === 'hokmnameh-release-evidence-v1' &&
    evidence.candidateCommit === candidate && evidence.environment === 'staging' &&
    evidence.policySha256 === policyDigest, 'evidence_scope');

  const issued = utc(evidence.issuedAt, 'evidence_time');
  require(issued <= now && issued >= interval.start &&
    now - issued <= policy.maxEvidenceAgeHours * HOUR, 'evidence_expired');
  let validUntil = Math.min(interval.end, issued + policy.maxEvidenceAgeHours * HOUR);
  function fresh(stamp, reason) {
    const time = utc(stamp, reason);
    require(time <= issued && time >= interval.start &&
      now - time <= policy.maxEvidenceAgeHours * HOUR, reason);
    validUntil = Math.min(validUntil, time + policy.maxEvidenceAgeHours * HOUR);
    return time;
  }

  const receiptIdentities = new Set();
  const claimReceipt = digest => {
    require(!receiptIdentities.has(digest), 'evidence_receipt_reused');
    receiptIdentities.add(digest);
  };
  const android = evidence.android;
  keys(android, ['applicationId', 'unityEditor', 'versionName', 'versionCode', 'targetApi', 'apkSha256',
    'releaseSigningVerified', 'signedAt', 'buildReceiptSha256'], 'android_evidence_schema');
  require(android.applicationId === policy.android.applicationId && android.unityEditor === policy.unityEditor &&
    typeof android.versionName === 'string' && /^\d{1,3}\.\d{1,3}\.\d{1,3}(?:-[a-z0-9.]{1,24})?$/.test(android.versionName) &&
    integer(android.versionCode, policy.android.minVersionCode, 2100000000) &&
    integer(android.targetApi, policy.android.minTargetApi, 100) && android.apkSha256 === apkDigest &&
    android.releaseSigningVerified === true && sha256(android.buildReceiptSha256), 'android_evidence_rejected');
  const signed = fresh(android.signedAt, 'android_build_time');
  claimReceipt(android.buildReceiptSha256);

  const crash = evidence.crash;
  keys(crash, ['apkSha256', 'windowStart', 'windowEnd', 'sessions', 'crashedSessions', 'receiptSha256'], 'crash_evidence_schema');
  const crashStart = utc(crash.windowStart, 'crash_window_start');
  const crashEnd = fresh(crash.windowEnd, 'crash_window_end');
  require(crash.apkSha256 === apkDigest && crashStart >= signed &&
    crashEnd - crashStart >= policy.crash.minWindowHours * HOUR &&
    integer(crash.sessions, policy.crash.minSessions, 10000000) &&
    integer(crash.crashedSessions, 0, crash.sessions) &&
    crash.crashedSessions * 10000 <= crash.sessions * policy.crash.maxCrashRateBps &&
    sha256(crash.receiptSha256), 'crash_acceptance');
  claimReceipt(crash.receiptSha256);

  require(Array.isArray(evidence.devices) && evidence.devices.length === 4, 'four_devices_required');
  const deviceAliases = new Set();
  const deviceReceipts = new Set();
  for (const device of evidence.devices) {
    keys(device, ['alias', 'platform', 'physical', 'androidApi', 'apkSha256', 'testedAt',
      'installLaunch', 'localPair', 'onlineMatch', 'reconnect', 'backgroundResume', 'receiptSha256'], 'device_evidence_schema');
    require(typeof device.alias === 'string' && /^device-[a-z0-9]{1,12}$/.test(device.alias) &&
      !deviceAliases.has(device.alias) && device.platform === 'android' && device.physical === true &&
      integer(device.androidApi, policy.android.minDeviceApi, 100) && device.apkSha256 === apkDigest &&
      fresh(device.testedAt, 'device_evidence_time') >= signed && sha256(device.receiptSha256) &&
      !deviceReceipts.has(device.receiptSha256) &&
      ['installLaunch', 'localPair', 'onlineMatch', 'reconnect', 'backgroundResume'].every(name => device[name] === true),
    'device_acceptance');
    deviceAliases.add(device.alias);
    deviceReceipts.add(device.receiptSha256);
    claimReceipt(device.receiptSha256);
  }

  const security = evidence.security;
  keys(security, ['testedAt', 'receiptSha256', 'permissionIsolation', 'replayResistance',
    'rateLimits', 'telemetryReview', 'dependencyReview'], 'security_evidence_schema');
  fresh(security.testedAt, 'security_evidence_time');
  require(sha256(security.receiptSha256) &&
    ['permissionIsolation', 'replayResistance', 'rateLimits', 'telemetryReview', 'dependencyReview']
      .every(name => security[name] === true), 'security_acceptance');
  claimReceipt(security.receiptSha256);

  const recovery = evidence.recovery;
  keys(recovery, ['backupSha256', 'restoreReceiptSha256', 'rollbackReceiptSha256', 'encryptedOffHostVerified',
    'isolatedRestore', 'migrationLedgerVerified', 'rollbackReadinessVerified', 'recoveryPointAt',
    'simulatedFailureAt', 'restoredAt', 'rollbackVerifiedAt', 'restoreDurationSeconds', 'rollbackImageDigest'],
  'recovery_evidence_schema');
  const recoveredPoint = utc(recovery.recoveryPointAt, 'backup_recovery_point');
  const failure = utc(recovery.simulatedFailureAt, 'recovery_simulated_time');
  const restored = fresh(recovery.restoredAt, 'recovery_evidence_time');
  fresh(recovery.rollbackVerifiedAt, 'rollback_evidence_time');
  require([recovery.backupSha256, recovery.restoreReceiptSha256, recovery.rollbackReceiptSha256].every(sha256) &&
    recovery.encryptedOffHostVerified === true && recovery.isolatedRestore === true &&
    recovery.migrationLedgerVerified === true && recovery.rollbackReadinessVerified === true &&
    recoveredPoint >= interval.start && recoveredPoint <= failure && failure <= restored &&
    (failure - recoveredPoint) / 1000 <= policy.recovery.maxRecoveryPointSeconds &&
    integer(recovery.restoreDurationSeconds, 1, policy.recovery.maxRestoreSeconds) &&
    recovery.restoreDurationSeconds * 1000 <= restored - failure &&
    restored - failure <= policy.recovery.maxRestoreSeconds * 1000 &&
    typeof recovery.rollbackImageDigest === 'string' && /^sha256:[0-9a-f]{64}$/.test(recovery.rollbackImageDigest),
  'recovery_acceptance');
  claimReceipt(recovery.restoreReceiptSha256);
  claimReceipt(recovery.rollbackReceiptSha256);

  return { receiptIdentities, summary: { devices: deviceAliases.size, crashSessions: crash.sessions,
    crashRateBps: Math.ceil(crash.crashedSessions * 10000 / crash.sessions),
    restoreDurationSeconds: recovery.restoreDurationSeconds,
    observedRecoveryElapsedSeconds: (restored - failure) / 1000,
    usableBeforeUtc: new Date(validUntil).toISOString() } };
}

function validateBundleBinding(binding, candidate, policyDigest, evidence, apkDigest, aabDigest, interval, policy, receiptIdentities, now) {
  keys(binding, ['schemaVersion', 'candidateCommit', 'policySha256', 'evidenceSha256',
    'apkSha256', 'aabSha256', 'applicationId', 'versionCode', 'versionName', 'targetApi',
    'unityEditor', 'reviewedAt', 'bundleSignatureVerified', 'installedApkDerivedFromBundle',
    'approvedEndpointBindingVerified', 'sourceMatchVerified', 'bindingReceiptSha256'], 'bundle_binding_schema');
  const android = evidence.document.android;
  require(binding.schemaVersion === 'hokmnameh-release-bundle-binding-v1' &&
    binding.candidateCommit === candidate && binding.policySha256 === policyDigest &&
    binding.evidenceSha256 === evidence.digest && binding.apkSha256 === apkDigest &&
    binding.aabSha256 === aabDigest && aabDigest !== apkDigest &&
    binding.applicationId === android.applicationId && binding.versionCode === android.versionCode &&
    binding.versionName === android.versionName && binding.targetApi === android.targetApi &&
    binding.unityEditor === android.unityEditor, 'bundle_binding_scope');
  const time = utc(binding.reviewedAt, 'bundle_binding_time');
  require(time >= utc(evidence.document.issuedAt, 'evidence_time') && time >= interval.start &&
    time <= now && now - time <= policy.maxEvidenceAgeHours * HOUR, 'bundle_binding_time');
  require(['bundleSignatureVerified', 'installedApkDerivedFromBundle', 'approvedEndpointBindingVerified',
    'sourceMatchVerified'].every(name => binding[name] === true) && sha256(binding.bindingReceiptSha256),
    'bundle_binding_acceptance');
  require(!receiptIdentities.has(binding.bindingReceiptSha256) &&
    binding.bindingReceiptSha256 !== evidence.document.recovery.backupSha256, 'bundle_binding_receipt_reused');
}

async function main(args) {
  if (args.length !== 7 && args.length !== 10) {
    throw new GateError('usage: node tools/verify-release-evidence.mjs <candidate-commit> <policy.json> <policy.sig> <trusted-policy-public.pem> <evidence.json> <evidence.sig> <tested.apk> [<candidate.aab> <binding.json> <binding.sig>]');
  }
  const [candidate, policyPath, policySignature, trustPath, evidencePath, evidenceSignature, artifactPath, bundlePath, bindingPath, bindingSignature] = args;
  require(/^[0-9a-f]{40}$/.test(candidate), 'candidate_commit');
  const root = readPublicKey(readBounded(trustPath, 1024).toString('utf8'));
  const policy = verifyDocument(policyPath, policySignature, root, 'policy', 16 * 1024);
  const interval = readPolicy(policy.document, root, Date.now());
  const evidence = verifyDocument(evidencePath, evidenceSignature, interval.evidenceKey, 'evidence', 64 * 1024);
  const apkDigest = await hashArtifact(artifactPath);
  const bundle = args.length === 10 ? {
    digest: await hashArtifact(bundlePath),
    binding: verifyDocument(bindingPath, bindingSignature, interval.evidenceKey, 'bundle_binding', 16 * 1024)
  } : null;
  const now = Date.now();
  require(now < interval.end, 'policy_inactive');
  const accepted = validateEvidence(evidence.document, candidate, policy.document, interval, policy.digest, apkDigest, now);
  if (bundle) {
    validateBundleBinding(bundle.binding.document, candidate, policy.digest, evidence, apkDigest,
      bundle.digest, interval, policy.document, accepted.receiptIdentities, now);
  }
  process.stdout.write(JSON.stringify({
    status: bundle ? 'CANDIDATE_PAIR_EVIDENCE_ACCEPTED' : 'EVIDENCE_ACCEPTED',
    scope: bundle ? 'exact-aab-with-tested-derived-apk' : 'staging-apk-only',
    ...(bundle ? { aabSha256: bundle.digest, bindingSha256: bundle.binding.digest } : {}),
    candidateCommit: candidate,
    apkSha256: apkDigest,
    policySha256: policy.digest,
    evidenceSha256: evidence.digest,
    ...accepted.summary
  }) + '\n');
}

try {
  await main(process.argv.slice(2));
} catch (error) {
  // Input file paths, payloads, key bytes, and provider diagnostics stay local.
  process.stderr.write(JSON.stringify({
    status: 'BLOCKED', reason: error instanceof GateError ? error.message : 'invalid_or_unreadable_input'
  }) + '\n');
  process.exitCode = 1;
}
