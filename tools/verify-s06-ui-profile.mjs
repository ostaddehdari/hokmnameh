// S06-W01-T03: a local-only UI profile sidecar is bound to the exact
// validated S13 receipt and APK. Shape validity is not device or GPU acceptance.
import { createHash } from 'node:crypto';
import { constants } from 'node:fs';
import { open } from 'node:fs/promises';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { parseUniqueEvidenceJson } from './strict-evidence-json.mjs';

const schema = 'hokmnameh-s06-ui-profile-v1';
const keys = ['schemaVersion','alias','candidateCommit','apkSha256','captureSha256','unityVersion','tier',
  'reportedSystemMemoryMiB','windows','reviewerChecks'];
const windowKeys = ['targetFps','geometryStable','start','end'];
const sampleKeys = ['width','height','safeLeft','safeBottom','safeRight','safeTop','dpi','allocatedBytes','reservedBytes'];
const tiers = new Set(['low','mid','high']);
const require = (condition,reason) => {if(!condition)throw Error(reason);};
const finite = (n,lo,hi) => typeof n==='number'&&Number.isFinite(n)&&n>=lo&&n<=hi;
const whole = (n,lo,hi) => Number.isSafeInteger(n)&&finite(n,lo,hi);
const shape = (item,fields) => item!==null&&typeof item==='object'&&!Array.isArray(item)&&
  Object.keys(item).length===fields.length&&fields.every(k=>Object.hasOwn(item,k));

async function readProfile(path) {
  const handle=await open(path,constants.O_RDONLY|(constants.O_NONBLOCK??0));
  try {
    const before=await handle.stat(),limit=32*1024;
    require(before.isFile()&&before.size>0&&before.size<=limit,'profile-file');
    const data=Buffer.alloc(limit+1);let used=0;
    while(used<data.length){
      const {bytesRead}=await handle.read(data,used,data.length-used,used);
      if(!bytesRead)break;used+=bytesRead;
    }
    const after=await handle.stat();
    require(used===before.size&&used<=limit&&after.size===before.size&&after.mtimeMs===before.mtimeMs&&
      after.ctimeMs===before.ctimeMs,'profile-file');
    const bytes=data.subarray(0,used);
    try{return {profile:parseUniqueEvidenceJson(new TextDecoder('utf-8',{fatal:true}).decode(bytes)),
      sha256:createHash('sha256').update(bytes).digest('hex')};}
    catch{throw Error('profile-json');}
  }finally{await handle.close();}
}

// Match the existing single-target necessary geometry guard in
// HandGridPolicy/SafeAreaLayout (C# float operations use fround). A reviewer
// cannot claim successful touch checks on a viewport where the runtime
// intentionally suppresses interaction. This is not a full layout audit.
function minimumTouch(sample) {
  const fl=Math.fround,dpi=fl(sample.dpi),dpiUsesFallback=dpi<80||dpi>640;
  const targetPixels=dpiUsesFallback?48:Math.max(48,fl(fl(48*dpi)/160));
  const width=fl(fl(sample.safeRight)-fl(sample.safeLeft));
  const height=fl(fl(sample.safeTop)-fl(sample.safeBottom));
  const scale=Math.min(fl(width/540),fl(height/950));
  const contentWidth=Math.min(fl(fl(width/scale)-36),720);
  const contentHeight=fl(fl(height/scale)-40);
  const fits=scale>0&&Number.isFinite(contentWidth)&&Number.isFinite(contentHeight)&&
    fl(sample.safeRight)-fl(sample.safeLeft)>=targetPixels&&
    fl(sample.safeTop)-fl(sample.safeBottom)>=targetPixels&&
    fl(fl(contentWidth-28)-8)*scale>=targetPixels&&contentHeight*scale>=targetPixels;
  return {dpiUsesFallback,targetPixels,fits};
}

function verifySample(sample) {
  require(shape(sample,sampleKeys)&&whole(sample.width,1,16384)&&whole(sample.height,1,16384)&&
    finite(sample.safeLeft,0,sample.width)&&finite(sample.safeRight,0,sample.width)&&
    finite(sample.safeBottom,0,sample.height)&&finite(sample.safeTop,0,sample.height)&&
    sample.safeRight>sample.safeLeft&&sample.safeTop>sample.safeBottom&&finite(sample.dpi,0,5000),
    'profile-geometry');
  require(minimumTouch(sample).fits,'profile-touch-geometry');
  // Zero means Unity profiler unavailable; these are allocator-pool counters,
  // not whole-device/GPU memory or a claim about sustained/peak allocations.
  require(whole(sample.allocatedBytes,1,128*1024**3)&&whole(sample.reservedBytes,sample.allocatedBytes,128*1024**3),
    'profile-memory');
}

const geometry=['width','height','safeLeft','safeBottom','safeRight','safeTop','dpi'];
function verifyProfile({profile:p,sha256},receipt,cohort) {
  require(shape(p,keys)&&p.schemaVersion===schema,'profile-shape');
  require(receipt&&p.alias===receipt.alias&&p.captureSha256===receipt.captureSha256&&
    p.candidateCommit===cohort.candidateCommit&&p.apkSha256===cohort.apkSha256&&p.unityVersion===receipt.unityVersion,
    'profile-identity');
  require(tiers.has(p.tier),'profile-tier');
  require(whole(p.reportedSystemMemoryMiB,1,1024*1024),'profile-memory');
  require(Array.isArray(p.reviewerChecks)&&p.reviewerChecks.length===4&&p.reviewerChecks.every(x=>x===true),
    'profile-review');
  require(Array.isArray(p.windows)&&p.windows.length===2,'profile-windows');
  for(const [i,w] of p.windows.entries()){
    require(shape(w,windowKeys)&&w.targetFps===(i===0?30:60)&&w.geometryStable===true,
      'profile-windows');
    verifySample(w.start);verifySample(w.end);
    require(geometry.every(k=>w.start[k]===w.end[k]),'profile-geometry');
  }
  return {alias:p.alias,tier:p.tier,profileSha256:sha256,captureSha256:p.captureSha256,
    reportedSystemMemoryMiB:p.reportedSystemMemoryMiB,
    unknownDpi:p.windows.some(w=>w.start.dpi===0),
    usesDpiFallback:p.windows.some(w=>minimumTouch(w.start).dpiUsesFallback),
    windows:p.windows.map((w,i)=>({targetFps:w.targetFps,frame:receipt.windows[i],
      allocatorStartBytes:w.start.allocatedBytes,allocatorEndBytes:w.end.allocatedBytes,
      allocatorDeltaBytes:w.end.allocatedBytes-w.start.allocatedBytes,
      reservedStartBytes:w.start.reservedBytes,reservedEndBytes:w.end.reservedBytes,
      touchTargetPixels:minimumTouch(w.start).targetPixels,dpiUsesFallback:minimumTouch(w.start).dpiUsesFallback,
      viewport:{width:w.start.width,height:w.start.height,dpi:w.start.dpi,
        safeLeft:w.start.safeLeft,safeBottom:w.start.safeBottom,safeRight:w.start.safeRight,safeTop:w.start.safeTop}})),
    batteryDropPercentagePoints:receipt.batteryDropPercentagePoints,captureSeconds:receipt.captureSeconds};
}

const reasons=new Set(['usage','base-cohort','profile-file','profile-json','profile-shape','profile-identity',
  'profile-tier','profile-memory','profile-review','profile-windows','profile-geometry','profile-touch-geometry','profile-cohort']);
try {
  const [commit,apk,...paths]=process.argv.slice(2);
  require(/^[0-9a-f]{40}$/.test(commit??'')&&typeof apk==='string'&&paths.length===8,'usage');
  const child=spawnSync(process.execPath,[fileURLToPath(new URL('./verify-s13-device-cohort.mjs',import.meta.url)),
    commit,apk,...paths.slice(0,4)],{encoding:'utf8',maxBuffer:128*1024});
  require(child.status===0,'base-cohort');
  let cohort;
  try {cohort=JSON.parse(child.stdout);}catch {throw Error('base-cohort');}
  require(cohort.result==='CAPTURE_SHAPE_VALID'&&cohort.candidateCommit===commit&&
    Array.isArray(cohort.devices)&&cohort.devices.length===4,'base-cohort');
  const verified=[];
  for(const path of paths.slice(4)){
    const loaded=await readProfile(path);
    const receipt=cohort.devices.find(d=>d.alias===loaded.profile?.alias);
    verified.push(verifyProfile(loaded,receipt,cohort));
  }
  require(new Set(verified.map(p=>p.alias)).size===4&&new Set(verified.map(p=>p.profileSha256)).size===4&&
    new Set(verified.map(p=>p.tier)).size===3,'profile-cohort');
  verified.sort((a,b)=>a.alias.localeCompare(b.alias));
  process.stdout.write(JSON.stringify({result:'UI_PROFILE_SHAPE_VALID',schemaVersion:'hokmnameh-s06-ui-cohort-v1',
    candidateCommit:commit,apkSha256:cohort.apkSha256,requiresIndependentAcceptance:true,
    memoryScope:'unity-allocator-boundaries-only',devices:verified})+'\n');
}catch(error){
  process.stderr.write('BLOCKED '+(reasons.has(error?.message)?error.message:'unreadable-input')+'\n');
  process.exitCode=1;
}
