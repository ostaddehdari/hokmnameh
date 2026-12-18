// S13-W01: offline shape and cross-artifact checks only. An independent
// reviewer owns attestation and any approved performance or battery limits.
import { createHash } from 'node:crypto';
import { createReadStream, constants } from 'node:fs';
import { parseUniqueEvidenceJson } from './strict-evidence-json.mjs';
import { open, stat } from 'node:fs/promises';

const aliases = new Set(['device-a', 'device-b', 'device-c', 'device-d']);
const captureKeys = [
  'schemaVersion', 'alias', 'candidateCommit', 'apkSha256', 'measuredAtUtc', 'unityVersion',
  'platform', 'physicalConfirmedByReviewer', 'installedApkHashMatched', 'windows', 'batteryStartPercent', 'batteryEndPercent',
  'batteryStartStatus', 'batteryEndStatus', 'captureSeconds', 'pauseResumeCycles',
  'reachabilityChanges', 'reviewerChecks'
];
const windowKeys = ['targetFps', 'measuredFrames', 'measuredSeconds', 'p95FrameMs'];
const hex40 = /^[0-9a-f]{40}$/;
const hex64 = /^[0-9a-f]{64}$/;
const utcSecond = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$/;
const digest = data => createHash('sha256').update(data).digest('hex');

function requireCondition(valid, reason) {
  if (!valid) throw new Error(reason);
}

function exactShape(item, keys) {
  return item !== null && typeof item === 'object' && !Array.isArray(item) &&
    Object.keys(item).length === keys.length && keys.every(key => Object.hasOwn(item, key));
}

function finiteRange(value, lo, hi) {
  return typeof value === 'number' && Number.isFinite(value) && value >= lo && value <= hi;
}

function validStamp(stamp) {
  if (typeof stamp !== 'string' || !utcSecond.test(stamp)) return false;
  const instant = new Date(stamp);
  return Number.isFinite(instant.valueOf()) &&
    instant.toISOString().replace('.000Z', 'Z') === stamp;
}

async function readCapture(path) {
  requireCondition((await stat(path)).isFile(), 'capture-file');
  const handle = await open(path, constants.O_RDONLY | (constants.O_NONBLOCK ?? 0));
  try {
    const limit = 32 * 1024;
    const info = await handle.stat();
    requireCondition(info.isFile() && info.size > 0 && info.size <= limit, 'capture-file');
    const data = Buffer.alloc(limit + 1);
    let used = 0;
    while (used < data.length) {
      const { bytesRead } = await handle.read(data, used, data.length - used, used);
      if (bytesRead === 0) break;
      used += bytesRead;
    }
    const after=await handle.stat();
    requireCondition(used === info.size && used <= limit && after.size===info.size &&
      after.mtimeMs===info.mtimeMs && after.ctimeMs===info.ctimeMs, 'capture-file');
    const bytes = data.subarray(0, used);
    let json;
    try { json=parseUniqueEvidenceJson(new TextDecoder('utf-8', { fatal: true }).decode(bytes)); }
    catch { throw new Error('capture-json'); }
    return { json, sha256: digest(bytes) };
  } finally {
    await handle.close();
  }
}

async function hashArtifact(path) {
  requireCondition((await stat(path)).isFile(), 'artifact-file');
  const handle=await open(path,constants.O_RDONLY | (constants.O_NONBLOCK ?? 0));
  try {
    const info=await handle.stat();
    requireCondition(info.isFile() && info.size>0 && info.size<=2*1024*1024*1024,'artifact-file');
    const hash=createHash('sha256');let size=0;
    for await(const bytes of createReadStream(path,{fd:handle.fd,autoClose:false})){
      size+=bytes.length;requireCondition(size<=info.size,'artifact-file');hash.update(bytes);
    }
    const after=await handle.stat();
    requireCondition(size===info.size&&after.size===info.size&&after.mtimeMs===info.mtimeMs&&after.ctimeMs===info.ctimeMs,'artifact-file');
    return hash.digest('hex');
  } finally { await handle.close(); }
}

function verifiedCapture({ json, sha256 }, expectedCommit, artifactSha256) {
  requireCondition(exactShape(json, captureKeys) &&
    json.schemaVersion === 'hokmnameh-s13-device-capture-v2' &&
    aliases.has(json.alias), 'capture-shape');
  requireCondition(json.candidateCommit === expectedCommit && hex64.test(json.apkSha256) &&
    json.apkSha256 === artifactSha256 && validStamp(json.measuredAtUtc) && Date.parse(json.measuredAtUtc) <= Date.now() &&
    typeof json.unityVersion === 'string' && /^[0-9]{4}\.[0-9]+\.[0-9]+[abfp][0-9]+$/.test(json.unityVersion),
  'capture-identity');
  requireCondition(json.platform === 'android' && json.physicalConfirmedByReviewer === true, 'physical-review');
  requireCondition(json.installedApkHashMatched === true, 'installed-artifact-review');
  requireCondition(Array.isArray(json.windows) && json.windows.length === 2, 'frame-windows');
  for (const [index, item] of json.windows.entries()) {
    requireCondition(exactShape(item, windowKeys) && item.targetFps === (index === 0 ? 30 : 60) &&
      Number.isInteger(item.measuredFrames) && finiteRange(item.measuredFrames, 1, 18000) &&
      finiteRange(item.measuredSeconds, 30, 120) && finiteRange(item.p95FrameMs, 0.01, 10000),
    'frame-window');
    // Nearest-rank p95: at least n-k+1 observed intervals are as long
    // as p95. If k==n, all n intervals are at most p95. Only enforce
    // mathematical consistency, not unapproved performance thresholds.
    const n=item.measuredFrames, k=Math.ceil(.95*n), ms=1000*item.measuredSeconds;
    const toleranceMs=.05;
    requireCondition(item.p95FrameMs*(n-k+1)<=ms+toleranceMs&&
      (k!==n||ms<=item.p95FrameMs*n+toleranceMs),'frame-window');
  }
  requireCondition(finiteRange(json.captureSeconds,62,1800)&&
    json.captureSeconds>=2+json.windows.reduce((total,item)=>total+item.measuredSeconds,0),
    'capture-duration');
  requireCondition(Array.isArray(json.reviewerChecks) && json.reviewerChecks.length === 4 &&
    json.reviewerChecks.every(result => result === true) &&
    Number.isInteger(json.pauseResumeCycles) && finiteRange(json.pauseResumeCycles, 1, 100) &&
    Number.isInteger(json.reachabilityChanges) && finiteRange(json.reachabilityChanges, 1, 1000), 'scenario-review');
  requireCondition(finiteRange(json.batteryStartPercent, 0, 100) && finiteRange(json.batteryEndPercent, 0, 100) &&
    json.batteryEndPercent <= json.batteryStartPercent && json.batteryStartStatus === 'Discharging' &&
    json.batteryEndStatus === 'Discharging' && finiteRange(json.captureSeconds, 62, 1800), 'battery-observation');
  return {
    alias: json.alias,
    captureSha256: sha256,
    unityVersion: json.unityVersion,
    windows: json.windows,
    batteryDropPercentagePoints: json.batteryStartPercent - json.batteryEndPercent,
    captureSeconds: json.captureSeconds
  };
}

const fixedReasons = new Set([
  'usage', 'capture-file', 'artifact-file', 'capture-shape', 'capture-identity', 'physical-review',
  'installed-artifact-review', 'frame-windows', 'frame-window', 'capture-duration', 'capture-json', 'scenario-review', 'battery-observation', 'cohort-distinct'
]);

try {
  const [commit, artifact, ...paths] = process.argv.slice(2);
  requireCondition(hex40.test(commit ?? '') && paths.length === 4 && typeof artifact === 'string', 'usage');
  const apkSha256 = await hashArtifact(artifact);
  const cohort = [];
  for (const file of paths) cohort.push(verifiedCapture(await readCapture(file), commit, apkSha256));
  requireCondition(new Set(cohort.map(item => item.alias)).size === 4 &&
    new Set(cohort.map(item => item.captureSha256)).size === 4 &&
    new Set(cohort.map(item => item.unityVersion)).size === 1, 'cohort-distinct');
  cohort.sort((a, b) => a.alias.localeCompare(b.alias));
  process.stdout.write(JSON.stringify({
    result: 'CAPTURE_SHAPE_VALID', schemaVersion: 'hokmnameh-s13-cohort-v2',
    candidateCommit: commit, apkSha256, devices: cohort
  }) + '\n');
} catch (error) {
  process.stderr.write('BLOCKED ' + (fixedReasons.has(error?.message) ? error.message : 'unreadable-input') + '\n');
  process.exitCode = 1;
}
