// Read-only structural check of real Editor-captured package inventory.
// Never installs packages, generates a lock, or claims actual bundle/visual acceptance.
import {openSync, fstatSync, readSync, closeSync, constants, statSync} from 'node:fs';
import {join} from 'node:path';
import {createHash} from 'node:crypto';
import {parseUniqueEvidenceJson} from './strict-evidence-json.mjs';

const LIMIT=1024*1024;
const targets=['com.unity.ugui','com.unity.addressables','com.unity.textmeshpro'];
const required=targets.slice(0,2);
const exactVersion=/^\d{1,4}\.\d{1,4}\.\d{1,4}$/;
const hex=/^[a-f0-9]{64}$/;
const object=x=>x!==null&&typeof x==='object'&&!Array.isArray(x);
const shape=(x,keys)=>object(x)&&Object.keys(x).length===keys.length&&keys.every(k=>Object.hasOwn(x,k));
const ok=(condition,reason)=>{if(!condition)throw Error(reason)};
const digest=b=>createHash('sha256').update(b).digest('hex');
const official=x=>x==='https://packages.unity.com'||x==='https://packages.unity.com/';
function bytes(path,reason){
  let fd;
  try{
    ok(statSync(path).isFile(),reason);
    fd=openSync(path,constants.O_RDONLY|(constants.O_NONBLOCK??0));
    const s=fstatSync(fd);
    ok(s.isFile()&&s.size>0&&s.size<=LIMIT,reason);
    const data=Buffer.alloc(s.size+1);
    let used=0;
    while(used<data.length){const n=readSync(fd,data,used,data.length-used,null);if(!n)break;used+=n;}
    const end=fstatSync(fd);
    ok(used===s.size&&end.size===s.size&&end.mtimeMs===s.mtimeMs&&end.ctimeMs===s.ctimeMs,reason);
    return data.subarray(0,used);
  }catch{throw Error(reason)}finally{if(fd!==undefined)closeSync(fd);}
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
const reasons=new Set(['usage','manifest-file','lock-file','project-version','inventory-file','manifest-json','lock-json','inventory-json','inventory-shape','inventory-binding','manifest-source','manifest-dependencies','lock-dependencies','package-resolution','registered-package','type-availability']);
try{
  const args=process.argv.slice(2);
  ok(args.length===2,'usage');
  const [project,receiptPath]=args;
  const manifestBytes=bytes(join(project,'Packages','manifest.json'),'manifest-file');
  const lockBytes=bytes(join(project,'Packages','packages-lock.json'),'lock-file');
  const pv=bytes(join(project,'ProjectSettings','ProjectVersion.txt'),'project-version').toString('utf8');
  const versionLines=pv.split(/\r?\n/).filter(s=>s.startsWith('m_EditorVersion: '));
  ok(versionLines.length===1&&/^m_EditorVersion: 6000\.3\.\d+f\d+$/.test(versionLines[0]),'project-version');
  const editor=versionLines[0].slice('m_EditorVersion: '.length);
  const manifest=json(manifestBytes,'manifest-json'),lock=json(lockBytes,'lock-json');
  const receipt=json(bytes(receiptPath,'inventory-file'),'inventory-json');
  ok(shape(receipt,['schemaVersion','editorVersion','observedAtUtc','manifestSha256','lockSha256','uiType','tmpType','addressablesType','packages'])&&
      receipt.schemaVersion==='hokmnameh-s06-package-inventory-v1'&&currentStamp(receipt.observedAtUtc)&&
      typeof receipt.uiType==='boolean'&&typeof receipt.tmpType==='boolean'&&typeof receipt.addressablesType==='boolean'&&
      typeof receipt.manifestSha256==='string'&&hex.test(receipt.manifestSha256)&&typeof receipt.lockSha256==='string'&&hex.test(receipt.lockSha256)&&
      Array.isArray(receipt.packages)&&receipt.packages.length>=2&&receipt.packages.length<=3,'inventory-shape');
  ok(receipt.editorVersion===editor&&receipt.manifestSha256===digest(manifestBytes)&&receipt.lockSha256===digest(lockBytes),'inventory-binding');
  ok(object(manifest)&&manifest.enableLockFile!==false&&(!Object.hasOwn(manifest,'registry')||official(manifest.registry))&&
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
  process.stdout.write(JSON.stringify({result:'PACKAGE_INVENTORY_SHAPE_VALID',scope:'package-inventory-only',editorVersion:editor,
    manifestSha256:receipt.manifestSha256,lockSha256:receipt.lockSha256,packages:receipt.packages})+'\n');
}catch(e){
  process.stderr.write('BLOCKED '+(reasons.has(e?.message)?e.message:'unreadable-input')+'\n');
  process.exitCode=1;
}
