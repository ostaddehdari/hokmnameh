import {createHash} from 'node:crypto';
import {mkdtemp,writeFile,rm,symlink,link,realpath} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {spawnSync} from 'node:child_process';
const work=await mkdtemp(join(await realpath(tmpdir()),'hokm-s13-shape-fixture-'));
try {
 const commit='a'.repeat(40),artifact=join(work,'opaque-synthetic-fixture.bin'),data=Buffer.from('SYNTHETIC SHAPE TEST NOT APK');
 await writeFile(artifact,data);const hash=createHash('sha256').update(data).digest('hex');
 const devices=['a','b','c','d'].map(alias=>({schemaVersion:'hokmnameh-s13-device-capture-v2',alias:'device-'+alias,candidateCommit:commit,apkSha256:hash,measuredAtUtc:'2026-01-01T00:00:00Z',unityVersion:'6000.0.1f1',platform:'android',physicalConfirmedByReviewer:true,installedApkHashMatched:true,windows:[{targetFps:30,measuredFrames:900,measuredSeconds:30,p95FrameMs:33},{targetFps:60,measuredFrames:1800,measuredSeconds:30,p95FrameMs:17}],batteryStartPercent:80,batteryEndPercent:79,batteryStartStatus:'Discharging',batteryEndStatus:'Discharging',captureSeconds:70,pauseResumeCycles:1,reachabilityChanges:1,reviewerChecks:[true,true,true,true]}));
 const files=devices.map((_,i)=>join(work,'capture-'+i+'.json'));
 const cases=[
 ['CAPTURE_SHAPE_VALID',null],
 ['physical-review',d=>d[0].physicalConfirmedByReviewer=false],
 ['installed-artifact-review',d=>d[0].installedApkHashMatched=false],
 ['capture-shape',d=>delete d[0].installedApkHashMatched],
 ['capture-identity',d=>d[0].measuredAtUtc='2099-01-01T00:00:00Z'],
 ['capture-identity',d=>d[0].apkSha256='0'.repeat(64)],
 ['cohort-distinct',d=>d[1].alias=d[0].alias],
 ['battery-observation',d=>d[0].batteryEndStatus='Charging'],
 ['frame-window',d=>d[0].windows[0].measuredSeconds=29],
 ['frame-window',d=>{d[0].windows[0].measuredFrames=1;d[0].windows[0].p95FrameMs=1;}],
 ['frame-window',d=>{d[0].windows[1].measuredFrames=18000;d[0].windows[1].p95FrameMs=1000;}],
 ['scenario-review',d=>d[0].reviewerChecks[0]=false],
 ['capture-shape',d=>d[0].unexpectedField='fixture'],
 ['capture-duration',d=>d[0].windows[1].measuredSeconds=90],
 ['capture-json',d=>d[0]=JSON.stringify(d[0]).replace('"measuredFrames":900','"measuredFrames":1,"measuredFrames":900')]
 ];
 for(const [reason,edit] of cases){
  const d=structuredClone(devices);if(edit)edit(d);await Promise.all(files.map((f,i)=>writeFile(f,typeof d[i]==='string'?d[i]:JSON.stringify(d[i]))));
  const r=spawnSync(process.execPath,['tools/verify-s13-device-cohort.mjs',commit,artifact,...files],{encoding:'utf8'});
  const ok=edit?(r.status===1&&r.stderr.trim()==='BLOCKED '+reason):(r.status===0&&JSON.parse(r.stdout).result===reason);
  if(!ok) throw Error('Synthetic device verifier unexpected result: '+reason);
  console.log('PASS: synthetic device capture shape '+reason);
 }
 console.log('PASS: S13-W01-T03 synthetic device verifier duration, unique JSON keys and file bounds; no APK, physical device or independent attestation');
 console.log('PASS: S13-W01-T03 installed artifact match assertion and future capture fence; synthetic only');
 console.log('PASS: S13-W01-T03 mathematically impossible frame percentile-duration receipts rejected; synthetic only');
 await Promise.all(files.map((f,i)=>writeFile(f,JSON.stringify(devices[i]))));
 function rejectInputs(checkArtifact,checkCaptures,reason){
  const r=spawnSync(process.execPath,['tools/verify-s13-device-cohort.mjs',commit,checkArtifact,...checkCaptures],{encoding:'utf8'});
  if(r.status!==1||r.stderr.trim()!=='BLOCKED '+reason)throw Error('Synthetic cohort input identity: '+reason);
 }
 rejectInputs(artifact,[files[0],files[0],files[2],files[3]],'capture-file');
 const hard=join(work,'hardlinked-capture');
 await link(files[0],hard);
 rejectInputs(artifact,files,'capture-file');
 await rm(hard);
 if(process.platform!=='win32'){
  const artifactAlias=join(work,'artifact-alias'),captureAlias=join(work,'capture-alias');
  await symlink(artifact,artifactAlias);await symlink(files[0],captureAlias);
  rejectInputs(artifactAlias,files,'artifact-file');
  rejectInputs(artifact,[captureAlias,...files.slice(1)],'capture-file');
 }
 console.log('PASS: S13-W01-T03 complete named APK/cohort input set and real filesystem aliases; synthetic only');
}finally {await rm(work,{recursive:true,force:true});}
