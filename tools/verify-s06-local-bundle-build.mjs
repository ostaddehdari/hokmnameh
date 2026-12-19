// Read-only preflight of an independently reviewed desktop local Addressables
// build directory. This is not a Catalog parser, resolver, signer or loader.
import {constants, lstatSync, realpathSync, openSync, fstatSync, readSync, closeSync, readdirSync} from 'node:fs';
import {resolve, relative, isAbsolute, dirname, basename, join, sep} from 'node:path';
import {createHash} from 'node:crypto';
import {parseUniqueEvidenceJson} from './strict-evidence-json.mjs';

const MAX_FILES=256, MAX_FILE=256*1024*1024, MAX_TOTAL=512*1024*1024, MAX_REVIEW=1024*1024;
const SHA=/^[0-9a-f]{64}$/, COMMIT=/^[0-9a-f]{40}$/;
const obj=o=>o!==null&&typeof o==='object'&&!Array.isArray(o);
const exact=(o,keys)=>obj(o)&&Object.keys(o).length===keys.length&&keys.every(k=>Object.hasOwn(o,k));
const ok=(v,code)=>{if(!v)throw Error(code)};
const stat=p=>lstatSync(p,{bigint:true});
const same=(a,b)=>a.dev===b.dev&&a.ino===b.ino&&a.size===b.size&&a.nlink===b.nlink&&
  a.mtimeNs===b.mtimeNs&&a.ctimeNs===b.ctimeNs;
function direct(p){ok(realpathSync(p)===p,'path-alias')}
function within(root,path){
  const rel=relative(root,path);
  return rel===''||(!isAbsolute(rel)&&rel!=='..'&&!rel.startsWith('..'+sep));
}
function regular(path,expectedSize,limit,capture=false){
  let fd;
  try{
    direct(path);
    const before=stat(path);
    ok(before.isFile()&&before.nlink===1n,'file-type');
    ok(before.size>0n&&before.size<=BigInt(limit)&&
      (expectedSize===null||before.size===BigInt(expectedSize)),'size-mismatch');
    fd=openSync(path,constants.O_RDONLY|(constants.O_NONBLOCK??0)|(constants.O_NOFOLLOW??0));
    const opened=fstatSync(fd,{bigint:true});
    ok(opened.isFile()&&same(before,opened),'inputs-changed');
    const size=Number(opened.size), chunk=Buffer.alloc(Math.min(size,1024*1024)), hash=createHash('sha256');
    const data=capture?Buffer.alloc(size):null;
    let used=0;
    while(used<size){
      const n=readSync(fd,chunk,0,Math.min(chunk.length,size-used),null);
      ok(n>0,'inputs-changed');
      const part=chunk.subarray(0,n);hash.update(part);
      if(data)part.copy(data,used);used+=n;
    }
    const extra=Buffer.alloc(1);
    ok(readSync(fd,extra,0,1,null)===0,'inputs-changed');
    const end=fstatSync(fd,{bigint:true}), named=stat(path);
    direct(path);
    ok(end.isFile()&&named.isFile()&&same(opened,end)&&same(opened,named),'inputs-changed');
    return {snapshot:opened,hash:hash.digest('hex'),data};
  }finally{if(fd!==undefined)closeSync(fd);}
}
function portablePath(path){
  if(typeof path!=='string'||path.length===0||path.length>240)return false;
  return path.split('/').every(part=>{
    if(!/^[A-Za-z0-9._-]+$/.test(part)||part==='.'||part==='..'||part.endsWith('.'))return false;
    const stem=part.split('.')[0];
    return !/^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9]|LPT[1-9])$/i.test(stem);
  });
}
function roleMatches(role,path){
  if(role==='bundle')return path.endsWith('.bundle');
  if(role==='catalog')return /\.(json|bin)$/.test(path);
  return role==='metadata'&&/\.(json|hash)$/.test(path);
}
function plan(review,source){
  ok(exact(review,['schemaVersion','sourceCommit','files'])&&
    review.schemaVersion==='hokmnameh-s06-local-bundle-build-v1'&&review.sourceCommit===source&&
    Array.isArray(review.files)&&review.files.length>=2&&review.files.length<=MAX_FILES,'review-shape');
  const files=new Map(), directories=new Map([['',new Set()]]), spelling=new Map(), roles={bundle:0,catalog:0,metadata:0};
  let total=0;
  for(const entry of review.files){
    ok(exact(entry,['path','role','sizeBytes','sha256'])&&portablePath(entry.path)&&roleMatches(entry.role,entry.path)&&
      Number.isSafeInteger(entry.sizeBytes)&&entry.sizeBytes>0&&entry.sizeBytes<=MAX_FILE&&
      typeof entry.sha256==='string'&&SHA.test(entry.sha256)&&!files.has(entry.path),'review-entry');
    ok((total+=entry.sizeBytes)<=MAX_TOTAL,'review-limit');
    const segments=entry.path.split('/');
    let parent='';
    for(let i=0;i<segments.length;i++){
      const segment=segments[i], full=parent?parent+'/'+segment:segment, dir=i<segments.length-1, key=full.toLowerCase();
      const prior=spelling.get(key);
      // Reject both inconsistent directory case and file/directory collisions,
      // not just duplicate leaf spellings on a case-sensitive filesystem.
      ok(!prior||(prior.path===full&&prior.dir===dir&&dir),'portable-collision');
      spelling.set(key,{path:full,dir});
      directories.get(parent).add(segment);
      if(dir&&!directories.has(full))directories.set(full,new Set());
      parent=full;
    }
    roles[entry.role]++;files.set(entry.path,entry);
  }
  ok(roles.catalog>=1&&roles.bundle>=1,'review-roles');
  return {files,directories,roles,total};
}
function scan(root,expected,prior){
  const observed=new Map(), ids=new Set();
  for(const [rel,names] of expected.directories){
    const dir=rel?join(root,...rel.split('/')):root;
    direct(dir);
    const a=stat(dir);
    ok(a.isDirectory(),'directory-type');
    const actual=readdirSync(dir);
    const b=stat(dir);
    ok(b.isDirectory()&&same(a,b),'inputs-changed');
    ok(actual.length===names.size&&actual.every(name=>names.has(name)),'tree-mismatch');
    observed.set(rel,{snapshot:b,hash:null});
  }
  for(const [rel,entry] of expected.files){
    const file=join(root,...rel.split('/'));
    const read=regular(file,entry.sizeBytes,MAX_FILE);
    ok(read.hash===entry.sha256,'file-digest');
    const id=read.snapshot.dev+':'+read.snapshot.ino;
    ok(!ids.has(id),'file-alias');ids.add(id);
    observed.set(rel,{snapshot:read.snapshot,hash:read.hash});
  }
  // Directory names and identities must still be the same after hashing the
  // entire file set. A second full pass also compares every named file.
  for(const [rel,old] of observed){
    const path=rel?join(root,...rel.split('/')):root;
    direct(path);
    const named=stat(path);
    ok(same(old.snapshot,named),'inputs-changed');
    if(prior){
      const first=prior.get(rel);
      ok(first&&same(first.snapshot,old.snapshot)&&first.hash===old.hash,'inputs-changed');
    }
  }
  return observed;
}
const reasons=new Set(['usage','review-binding','review-location','root-location','path-alias','file-type','size-mismatch',
  'inputs-changed','review-json','review-shape','review-entry','review-limit','portable-collision','review-roles',
  'directory-type','tree-mismatch','file-digest','file-alias']);
try{
  const args=process.argv.slice(2);
  ok(args.length===4&&SHA.test(args[2])&&COMMIT.test(args[3]),'usage');
  const root=resolve(args[0]),reviewPath=resolve(args[1]),expectedDigest=args[2],source=args[3];
  ok(basename(root)==='aa'&&basename(dirname(root))==='StreamingAssets','root-location');
  ok(!within(root,reviewPath),'review-location');
  const reviewed=regular(reviewPath,null,MAX_REVIEW,true);
  ok(reviewed.hash===expectedDigest,'review-binding');
  let ledger;try{ledger=parseUniqueEvidenceJson(new TextDecoder('utf-8',{fatal:true}).decode(reviewed.data));}
  catch{throw Error('review-json')}
  const expected=plan(ledger,source);
  const first=scan(root,expected,null);
  scan(root,expected,first);
  const last=regular(reviewPath,null,MAX_REVIEW);
  ok(last.hash===reviewed.hash&&same(last.snapshot,reviewed.snapshot),'inputs-changed');
  process.stdout.write(JSON.stringify({result:'LOCAL_BUNDLE_BUILD_BYTES_MATCH',scope:'desktop-local-build-bytes-only',
    sourceCommit:source,reviewSha256:expectedDigest,files:expected.files.size,roles:expected.roles,totalBytes:expected.total,
    providerVerified:false,androidArchiveVerified:false,reviewerAuthenticated:false,releaseAccepted:false})+'\n');
}catch(e){
  process.stderr.write('BLOCKED '+(reasons.has(e?.message)?e.message:'unreadable-input')+'\n');
  process.exitCode=1;
}
