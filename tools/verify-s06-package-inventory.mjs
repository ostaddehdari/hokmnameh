// Read-only structural check of real Editor-captured package inventory.
// Never installs packages, generates a lock, or claims actual bundle/visual acceptance.
import {openSync, fstatSync, readSync, closeSync, constants, lstatSync} from 'node:fs';
import {join} from 'node:path';
import {createHash} from 'node:crypto';
import {parseUniqueEvidenceJson} from './strict-evidence-json.mjs';

const LIMIT=1024*1024;
const targets=['com.unity.ugui','com.unity.addressables','com.unity.textmeshpro'];
const required=targets.slice(0,2);
const exactVersion=/^(0|[1-9]\d{0,3})\.(0|[1-9]\d{0,3})\.(0|[1-9]\d{0,3})$/;
const hex=/^[a-f0-9]{64}$/;
const object=x=>x!==null&&typeof x==='object'&&!Array.isArray(x);
const shape=(x,keys)=>object(x)&&Object.keys(x).length===keys.length&&keys.every(k=>Object.hasOwn(x,k));
const ok=(condition,reason)=>{if(!condition)throw Error(reason)};
const digest=b=>createHash('sha256').update(b).digest('hex');
const official=x=>x==='https://packages.unity.com'||x==='https://packages.unity.com/';
// Direct project metadata must be regular files. Compare the pathname's
// identity with the opened descriptor and its final pathname observation;
// O_NOFOLLOW is additional protection where the host exposes it.
const fileSnapshot=(a,b)=>a.dev===b.dev&&a.ino===b.ino&&a.size===b.size&&
  a.mtimeMs===b.mtimeMs&&a.ctimeMs===b.ctimeMs;
const fileReads=new Map(), directories=new Map();
function readFile(path,reason){
  let fd;
  try{
    const before=lstatSync(path);ok(before.isFile(),reason);
    fd=openSync(path,constants.O_RDONLY|(constants.O_NONBLOCK??0)|(constants.O_NOFOLLOW??0));
    const s=fstatSync(fd);
    ok(s.isFile()&&fileSnapshot(before,s)&&s.size>0&&s.size<=LIMIT,reason);
    const data=Buffer.alloc(s.size+1);
    let used=0;
    while(used<data.length){const n=readSync(fd,data,used,data.length-used,null);if(!n)break;used+=n;}
    const end=fstatSync(fd),named=lstatSync(path);
    ok(used===s.size&&end.isFile()&&named.isFile()&&fileSnapshot(s,end)&&fileSnapshot(s,named),reason);
    return {data:data.subarray(0,used),snapshot:s};
  }catch{throw Error(reason)}finally{if(fd!==undefined)closeSync(fd);}
}
function bytes(path,reason){
  const read=readFile(path,reason),hash=digest(read.data),prior=fileReads.get(path);
  if(prior)ok(fileSnapshot(prior.snapshot,read.snapshot)&&prior.hash===hash,'inputs-changed');
  else fileReads.set(path,{snapshot:read.snapshot,hash,reason});
  return read.data;
}
function directory(path,reason){
  try{
    const current=lstatSync(path);ok(current.isDirectory(),reason);
    const prior=directories.get(path);
    if(prior)ok(prior.dev===current.dev&&prior.ino===current.ino,'inputs-changed');
    else directories.set(path,current);
  }catch(e){throw Error(e?.message==='inputs-changed'?'inputs-changed':reason)}
}
// No claim of an atomic filesystem snapshot or installed package contents:
// require all named files/directories still match at the end of validation.
function finishSnapshot(){
  for(const [path,prior] of fileReads){
    const read=readFile(path,'inputs-changed');
    ok(fileSnapshot(prior.snapshot,read.snapshot)&&prior.hash===digest(read.data),'inputs-changed');
  }
  for(const path of directories.keys())directory(path,'inputs-changed');
}
function json(data,reason){
  try{return parseUniqueEvidenceJson(new TextDecoder('utf-8',{fatal:true}).decode(data));}
  catch{throw Error(reason);}
}
function currentStamp(x){
  if(typeof x!=='string'||!/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$/.test(x))return false;
  const t=Date.parse(x);
  return Number.isFinite(t)&&t<=Date.now()&&new Date(t).toISOString().replace('.000Z','Z')===x;
}
// Read-only audit of the *recorded* lock graph, not a UPM resolver or
// content/provenance attestation. This checkout intentionally uses only Unity
// packages and its one embedded pure rules package. Other sources must be
// separately reviewed rather than resolved by this offline tool.
const unityName=x=>typeof x==='string'&&x.length<=128&&/^com\.unity\.[a-z0-9-]+(?:\.[a-z0-9-]+)*$/.test(x);
const version=x=>typeof x==='string'&&exactVersion.test(x);
const core='com.hokmnameh.core';
function compareVersion(a,b){
  const aa=a.split('.').map(Number),bb=b.split('.').map(Number);
  for(let i=0;i<3;i++){if(aa[i]!==bb[i])return aa[i]-bb[i];}
  return 0;
}
function auditGraph(project,direct,locked){
  const names=Object.keys(locked),roots=Object.keys(direct);
  ok(names.length>0&&names.length<=512&&roots.length>0&&roots.length<=512,'graph-limit');
  for(const name of roots){
    ok(unityName(name)&&version(direct[name]),'graph-manifest-source');
    const entry=locked[name];
    ok(Object.hasOwn(locked,name)&&object(entry)&&entry.version===direct[name]&&entry.depth===0,'graph-direct');
  }
  let edgeCount=0;const differences=[];
  for(const name of names){
    const entry=locked[name];
    ok(object(entry)&&Number.isSafeInteger(entry.depth)&&entry.depth>=0&&entry.depth<=128&&
      object(entry.dependencies),'graph-entry');
    if(name===core){
      // Embedded rules are an additional root, not an externally installed
      // package. Check the known local path without following a symlink.
      const folder=join(project,'Packages',core),path=join(folder,'package.json');
      ok(entry.source==='embedded'&&entry.version==='file:'+core&&entry.depth===0&&
        !Object.hasOwn(entry,'url')&&Object.keys(entry.dependencies).length===0,'graph-embedded');
      let embedded;
      try{
        directory(folder,'graph-embedded');
        embedded=json(bytes(path,'graph-embedded'),'graph-embedded');
      }catch{throw Error('graph-embedded');}
      ok(object(embedded)&&embedded.name===core&&version(embedded.version)&&
        (!Object.hasOwn(embedded,'dependencies')||(object(embedded.dependencies)&&Object.keys(embedded.dependencies).length===0)),
        'graph-embedded');
      roots.push(name);
    }else{
      ok(unityName(name)&&version(entry.version)&&
        (entry.source==='registry'&&official(entry.url)||
          entry.source==='builtin'&&(!Object.hasOwn(entry,'url')||official(entry.url))),
        'graph-source');
    }
    for(const [dep,requested] of Object.entries(entry.dependencies)){
      ok(++edgeCount<=4096,'graph-limit');
      ok(unityName(dep)&&version(requested)&&Object.hasOwn(locked,dep)&&object(locked[dep])&&version(locked[dep].version),
        'graph-dependency');
      const resolved=locked[dep].version;
      // Do not infer the result of Unity's conflict resolver. A downgrade
      // or changed major needs explicit review; higher same-major versions
      // are recorded as differences, not declared compatible.
      ok(compareVersion(resolved,requested)>=0&&resolved.split('.')[0]===requested.split('.')[0],'graph-version-conflict');
      if(resolved!==requested)differences.push({from:name,dependency:dep,requested,resolved});
    }
  }
  // Compute shortest graph distance from the manifest and allowed embedded root.
  const distances=new Map(roots.map(name=>[name,0])),queue=[...distances.keys()];
  for(let i=0;i<queue.length;i++){
    const name=queue[i];
    for(const dep of Object.keys(locked[name].dependencies)){
      if(!distances.has(dep)){distances.set(dep,distances.get(name)+1);queue.push(dep);}
    }
  }
  ok(distances.size===names.length,'graph-unreachable');
  ok(names.every(name=>locked[name].depth===distances.get(name)),'graph-depth');
  // No cycle may be silently trusted by this offline preflight.
  const incoming=new Map(names.map(name=>[name,0]));
  for(const name of names)for(const dep of Object.keys(locked[name].dependencies))incoming.set(dep,incoming.get(dep)+1);
  const ready=names.filter(name=>incoming.get(name)===0);
  for(let i=0;i<ready.length;i++)for(const dep of Object.keys(locked[ready[i]].dependencies)){
    incoming.set(dep,incoming.get(dep)-1);if(incoming.get(dep)===0)ready.push(dep);
  }
  ok(ready.length===names.length,'graph-cycle');
  differences.sort((a,b)=>a.from.localeCompare(b.from)||a.dependency.localeCompare(b.dependency));
  return {recordedNodes:names.length,recordedEdges:edgeCount,embeddedCoreInLock:Object.hasOwn(locked,core),
    versionDifferences:differences,requiresIndependentResolutionReview:true};
}
// Version 2 additionally reconciles the entire registered metadata snapshot.
function registeredGraph(project,locked,receipt,targetsObserved){
  const folder=join(project,'Packages',core),path=join(folder,'package.json');
  let file,embedded;
  try{
    directory(folder,'registered-core');
    file=bytes(path,'registered-core');embedded=json(file,'registered-core');
  }catch{throw Error('registered-core')}
  ok(object(embedded)&&embedded.name===core&&version(embedded.version)&&
    (!Object.hasOwn(embedded,'dependencies')||(object(embedded.dependencies)&&Object.keys(embedded.dependencies).length===0))&&
    receipt.coreManifestSha256===digest(file),'registered-core');
  const expected=new Set([...Object.keys(locked),core]);
  const observed=new Set();let observedEdges=0;
  ok(Array.isArray(receipt.registeredPackages)&&receipt.registeredPackages.length<=513&&
    receipt.registeredPackages.length===expected.size,'registered-graph');
  for(const entry of receipt.registeredPackages){
    ok(shape(entry,['name','version','source','dependencies'])&&expected.has(entry.name)&&
      !observed.has(entry.name)&&version(entry.version)&&Array.isArray(entry.dependencies),'registered-graph');
    observed.add(entry.name);
    const lockEntry=locked[entry.name],isCore=entry.name===core;
    ok(isCore?entry.source==='Embedded'&&entry.version===embedded.version:
      entry.version===lockEntry.version&&entry.source===(lockEntry.source==='registry'?'Registry':'BuiltIn'),
      'registered-version-source');
    const deps=isCore?{}:lockEntry.dependencies;
    ok(entry.dependencies.length===Object.keys(deps).length,'registered-edges');
    const seen=new Set();
    for(const edge of entry.dependencies){
      ok(++observedEdges<=4096&&shape(edge,['name','version'])&&typeof edge.name==='string'&&
        Object.hasOwn(deps,edge.name)&&edge.version===deps[edge.name]&&!seen.has(edge.name),'registered-edges');
      seen.add(edge.name);
    }
    const target=targetsObserved.get(entry.name);
    if(target)ok(target.version===entry.version&&target.source===entry.source,'registered-target-mismatch');
  }
  ok(observed.size===expected.size,'registered-graph');
  return {observedPackages:observed.size,observedEdges,embeddedCoreManifestSha256:receipt.coreManifestSha256,
    registeredMetadataMatchesRecordedGraph:true,requiresIndependentResolutionReview:true};
}
const reasons=new Set(['usage','project-directory','inputs-changed','manifest-file','lock-file','project-version','inventory-file','manifest-json','lock-json','inventory-json','inventory-shape','inventory-binding','manifest-source','manifest-dependencies','lock-dependencies','package-resolution','registered-package','type-availability','graph-limit','graph-manifest-source','graph-direct','graph-entry','graph-embedded','graph-source','graph-dependency','graph-version-conflict','graph-unreachable','graph-depth','graph-cycle','registered-core','registered-graph','registered-version-source','registered-edges','registered-target-mismatch']);
try{
  const args=process.argv.slice(2);
  ok(args.length===2,'usage');
  const [project,receiptPath]=args;
  directory(project,'project-directory');
  directory(join(project,'Packages'),'project-directory');
  directory(join(project,'ProjectSettings'),'project-directory');
  const manifestBytes=bytes(join(project,'Packages','manifest.json'),'manifest-file');
  const lockBytes=bytes(join(project,'Packages','packages-lock.json'),'lock-file');
  const pv=bytes(join(project,'ProjectSettings','ProjectVersion.txt'),'project-version').toString('utf8');
  const versionLines=pv.split(/\r?\n/).filter(s=>s.startsWith('m_EditorVersion: '));
  ok(versionLines.length===1&&/^m_EditorVersion: 6000\.3\.\d+f\d+$/.test(versionLines[0]),'project-version');
  const editor=versionLines[0].slice('m_EditorVersion: '.length);
  const manifest=json(manifestBytes,'manifest-json'),lock=json(lockBytes,'lock-json');
  const receipt=json(bytes(receiptPath,'inventory-file'),'inventory-json');
  const v2=receipt?.schemaVersion==='hokmnameh-s06-package-inventory-v2';
  const fields=['schemaVersion','editorVersion','observedAtUtc','manifestSha256','lockSha256','uiType','tmpType','addressablesType','packages'];
  if(v2)fields.push('coreManifestSha256','registeredPackages');
  ok(shape(receipt,fields)&&
      (v2||receipt.schemaVersion==='hokmnameh-s06-package-inventory-v1')&&currentStamp(receipt.observedAtUtc)&&
      (!v2||(typeof receipt.coreManifestSha256==='string'&&hex.test(receipt.coreManifestSha256)))&&
      typeof receipt.uiType==='boolean'&&typeof receipt.tmpType==='boolean'&&typeof receipt.addressablesType==='boolean'&&
      typeof receipt.manifestSha256==='string'&&hex.test(receipt.manifestSha256)&&typeof receipt.lockSha256==='string'&&hex.test(receipt.lockSha256)&&
      Array.isArray(receipt.packages)&&receipt.packages.length>=2&&receipt.packages.length<=3,'inventory-shape');
  ok(receipt.editorVersion===editor&&receipt.manifestSha256===digest(manifestBytes)&&receipt.lockSha256===digest(lockBytes),'inventory-binding');
  ok(object(manifest)&&(!Object.hasOwn(manifest,'enableLockFile')||manifest.enableLockFile===true)&&(!Object.hasOwn(manifest,'registry')||official(manifest.registry))&&
      (!Object.hasOwn(manifest,'scopedRegistries')||(Array.isArray(manifest.scopedRegistries)&&manifest.scopedRegistries.length===0)),'manifest-source');
  ok(object(manifest.dependencies)&&required.every(k=>typeof manifest.dependencies[k]==='string'&&exactVersion.test(manifest.dependencies[k])),'manifest-dependencies');
  ok(object(lock)&&object(lock.dependencies),'lock-dependencies');
  const packages=new Map();
  for(const entry of receipt.packages){
    ok(shape(entry,['name','version','source'])&&targets.includes(entry.name)&&typeof entry.version==='string'&&exactVersion.test(entry.version)&&
        !packages.has(entry.name)&&['Registry','BuiltIn'].includes(entry.source),'registered-package');
    packages.set(entry.name,entry);
  }
  for(const name of targets){
    const direct=Object.hasOwn(manifest.dependencies,name);
    const resolved=Object.hasOwn(lock.dependencies,name);
    if(!required.includes(name)&&!direct&&!resolved&&!packages.has(name))continue; // TMP may be provided by uGUI.
    ok(resolved&&packages.has(name),'package-resolution');
    const entry=lock.dependencies[name],loaded=packages.get(name);
    ok(object(entry)&&typeof entry.version==='string'&&exactVersion.test(entry.version)&&Number.isSafeInteger(entry.depth)&&entry.depth>=0&&
        entry.depth<=128&&object(entry.dependencies)&&entry.version===loaded.version&&
        entry.source===(loaded.source==='Registry'?'registry':'builtin')&&
        (name!=='com.unity.addressables'||entry.source==='registry')&&
        (entry.source!=='registry'||official(entry.url))&&
        (!direct||(typeof manifest.dependencies[name]==='string'&&exactVersion.test(manifest.dependencies[name])&&entry.version===manifest.dependencies[name]&&entry.depth===0)),
        'package-resolution');
  }
  ok(receipt.uiType&&receipt.tmpType&&receipt.addressablesType,'type-availability');
  const graph=auditGraph(project,manifest.dependencies,lock.dependencies);
  const observed=v2?registeredGraph(project,lock.dependencies,receipt,packages):null;
  finishSnapshot();
  process.stdout.write(JSON.stringify({result:'PACKAGE_INVENTORY_SHAPE_VALID',scope:'package-inventory-only',editorVersion:editor,
    manifestSha256:receipt.manifestSha256,lockSha256:receipt.lockSha256,packages:receipt.packages,recordedGraph:graph,
    registeredGraph:observed,fullRegisteredMetadataObserved:v2})+'\n');
}catch(e){
  process.stderr.write('BLOCKED '+(reasons.has(e?.message)?e.message:'unreadable-input')+'\n');
  process.exitCode=1;
}
