import {createHash} from 'node:crypto';
import {mkdtemp,writeFile,rm,symlink,realpath} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {spawnSync} from 'node:child_process';

const sha=b=>createHash('sha256').update(b).digest('hex');
const work=await mkdtemp(join(await realpath(tmpdir()),'hokm-s06-ui-profile-fixture-'));
try{
  const commit='a'.repeat(40),apk=join(work,'synthetic.bin'),bytes=Buffer.from('SYNTHETIC SHAPE TEST NOT APK');
  await writeFile(apk,bytes);const apkSha256=sha(bytes),unityVersion='6000.3.0f1';
  const aliases=['device-a','device-b','device-c','device-d'];
  const captures=aliases.map(alias=>({
    schemaVersion:'hokmnameh-s13-device-capture-v2',alias,candidateCommit:commit,apkSha256,
    measuredAtUtc:'2026-01-01T00:00:00Z',unityVersion,platform:'android',physicalConfirmedByReviewer:true,
    installedApkHashMatched:true,windows:[{targetFps:30,measuredFrames:900,measuredSeconds:30,p95FrameMs:33},
      {targetFps:60,measuredFrames:1800,measuredSeconds:30,p95FrameMs:17}],
    batteryStartPercent:80,batteryEndPercent:79,batteryStartStatus:'Discharging',batteryEndStatus:'Discharging',
    captureSeconds:70,pauseResumeCycles:1,reachabilityChanges:1,reviewerChecks:[true,true,true,true]
  }));
  const cpaths=aliases.map(a=>join(work,a+'.json')),ppaths=aliases.map(a=>join(work,a+'-profile.json'));
  const raws=captures.map(c=>JSON.stringify(c));await Promise.all(cpaths.map((p,i)=>writeFile(p,raws[i])));
  const profile=aliases.map((alias,i)=>{
    const start={width:360,height:800,safeLeft:0,safeBottom:24,safeRight:360,safeTop:776,dpi:160,
      allocatedBytes:50000000,reservedBytes:70000000};
    const end={...start,allocatedBytes:51000000};
    return {schemaVersion:'hokmnameh-s06-ui-profile-v1',alias,candidateCommit:commit,apkSha256,
      captureSha256:sha(raws[i]),unityVersion,tier:['low','mid','high','high'][i],reportedSystemMemoryMiB:4096,
      windows:[{targetFps:30,geometryStable:true,start,end},{targetFps:60,geometryStable:true,start:{...start},end:{...end}}],
      reviewerChecks:[true,true,true,true]};
  });
  const cases=[
    ['UI_PROFILE_SHAPE_VALID',null],
    ['profile-identity',p=>p[0].captureSha256='0'.repeat(64)],
    ['profile-identity',p=>p[0].candidateCommit='b'.repeat(40)],
    ['profile-identity',p=>p[0].unityVersion='6000.0.1f1'],
    ['profile-identity',p=>p[0].apkSha256='0'.repeat(64)],
    ['profile-tier',p=>p[0].tier='unclassified'],
    ['profile-cohort',p=>p[0].tier='high'],
    ['profile-cohort',p=>p[1]=structuredClone(p[0])],
    ['profile-review',p=>p[0].reviewerChecks[1]=false],
    ['profile-memory',p=>p[0].windows[0].start.allocatedBytes=0],
    ['profile-memory',p=>p[0].windows[0].end.reservedBytes=1],
    ['profile-memory',p=>p[0].reportedSystemMemoryMiB=0],
    ['profile-geometry',p=>p[0].windows[0].start.safeRight=361],
    ['profile-geometry',p=>p[0].windows[0].end.safeTop=775],
    // Stable and positive is measurement data, not a usable interactive viewport.
    ['profile-touch-geometry',p=>{for(const s of [p[0].windows[0].start,p[0].windows[0].end])s.safeRight=12;}],
    ['profile-touch-geometry',p=>{for(const s of [p[0].windows[0].start,p[0].windows[0].end])s.safeTop=50;}],
    ['profile-touch-geometry',p=>{for(const s of [p[0].windows[0].start,p[0].windows[0].end]){s.safeRight=100;s.dpi=640;}}],
    ['profile-touch-geometry',p=>{for(const s of [p[0].windows[0].start,p[0].windows[0].end])s.safeRight=48;}],
    ['profile-windows',p=>p[0].windows[0].geometryStable=false],
    ['profile-windows',p=>p[0].windows.reverse()],
    ['profile-shape',p=>p[0].unexpected='fixture'],
    ['profile-json',p=>p[0]=JSON.stringify(p[0]).replace('"width":360','"width":20,"width":360')]
  ];
  for(const [expected,edit] of cases){
    const data=structuredClone(profile);if(edit)edit(data);
    await Promise.all(ppaths.map((p,i)=>writeFile(p,typeof data[i]==='string'?data[i]:JSON.stringify(data[i]))));
    const r=spawnSync(process.execPath,['tools/verify-s06-ui-profile.mjs',commit,apk,...cpaths,...ppaths],{encoding:'utf8'});
    if(edit){
      if(r.status!==1||r.stderr.trim()!=='BLOCKED '+expected)throw Error('Unexpected synthetic rejection: '+expected+' '+r.stderr);
    }else{
      const out=JSON.parse(r.stdout);
      if(r.status!==0||out.result!==expected||out.requiresIndependentAcceptance!==true||
        out.memoryScope!=='unity-allocator-boundaries-only'||out.devices.length!==4||
        out.devices[0].windows[0].allocatorDeltaBytes!==1000000)throw Error('Unexpected synthetic pass');
    }
    console.log('PASS: synthetic S06 UI profile '+expected);
  }
  for(const [dpi,expectedUnknown,expectedFallback,target] of [[0,true,true,48],[700,false,true,48],[640,false,false,192]]){
    const data=structuredClone(profile);
    for(const w of data[0].windows)for(const s of [w.start,w.end])s.dpi=dpi;
    await Promise.all(ppaths.map((p,i)=>writeFile(p,JSON.stringify(data[i]))));
    const r=spawnSync(process.execPath,['tools/verify-s06-ui-profile.mjs',commit,apk,...cpaths,...ppaths],{encoding:'utf8'});
    if(r.status!==0)throw Error('Valid synthetic DPI profile rejected '+r.stderr);
    const out=JSON.parse(r.stdout),device=out.devices[0];
    if(device.unknownDpi!==expectedUnknown||device.usesDpiFallback!==expectedFallback||
      device.windows.some(w=>w.touchTargetPixels!==target||w.dpiUsesFallback!==expectedFallback))
      throw Error('Reported DPI and touch target provenance mismatch');
  }
  console.log('PASS: S06/S13 impossible touch geometry rejected and reported DPI fallback distinguished; synthetic only');
  // Existing cohort receipt changed after sidecar creation: even if still
  // valid S13 JSON, the exact original bytes are required.
  await Promise.all(ppaths.map((p,i)=>writeFile(p,JSON.stringify(profile[i]))));
  await writeFile(cpaths[0],raws[0]+' ');
  const changed=spawnSync(process.execPath,['tools/verify-s06-ui-profile.mjs',commit,apk,...cpaths,...ppaths],{encoding:'utf8'});
  if(changed.status!==1||changed.stderr.trim()!=='BLOCKED profile-identity')throw Error('Receipt byte binding failed');
  console.log('PASS: S06 exact receipt hash, four aliases and three reviewer tiers; synthetic only, no APK/device/GPU evidence');
  await writeFile(cpaths[0],raws[0]);
  function rejectPaths(c,p,reason){
    const r=spawnSync(process.execPath,['tools/verify-s06-ui-profile.mjs',commit,apk,...c,...p],{encoding:'utf8'});
    if(r.status!==1||r.stderr.trim()!=='BLOCKED '+reason)throw Error('Synthetic shared cohort path fence '+reason+' '+r.stderr);
  }
  rejectPaths(cpaths,[cpaths[0],...ppaths.slice(1)],'profile-file');
  rejectPaths([cpaths[0],cpaths[0],...cpaths.slice(2)],ppaths,'base-cohort');
  if(process.platform!=='win32'){
    const alias=join(work,'sidecar-alias');await symlink(ppaths[0],alias);
    rejectPaths(cpaths,[alias,...ppaths.slice(1)],'profile-file');
  }
  console.log('PASS: S06-W01-T03/S13-W01-T03 one named APK, cohort and UI sidecar snapshot; synthetic only');
}finally{await rm(work,{recursive:true,force:true});}
