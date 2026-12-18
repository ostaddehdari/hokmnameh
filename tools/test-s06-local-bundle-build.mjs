// Real temporary filesystem fixtures. No actual catalog or Unity bundle produced.
import assert from 'node:assert/strict';
import {mkdtempSync, mkdirSync, writeFileSync, rmSync, symlinkSync, linkSync, realpathSync} from 'node:fs';
import {join, dirname} from 'node:path';
import {tmpdir} from 'node:os';
import {createHash} from 'node:crypto';
import {spawnSync} from 'node:child_process';
import {fileURLToPath} from 'node:url';

const cli=fileURLToPath(new URL('./verify-s06-local-bundle-build.mjs',import.meta.url));
const sha=data=>createHash('sha256').update(data).digest('hex');
const source='a'.repeat(40);
const temp=mkdtempSync(join(realpathSync(tmpdir()),'hokm-s06-local-build-'));
let passed=0;
function fixture(){
  const base=join(temp,String(++passed)), root=join(base,'StreamingAssets','aa');
  mkdirSync(root,{recursive:true});
  const data={'Android/portrait.bundle':'bundle-fixture-1','Android/shared.bundle':'bundle-fixture-2',
    'catalog.bin':'opaque-catalog-fixture','settings.json':'{"fixture":true}'};
  const files=Object.entries(data).map(([path,value])=>{
    const f=join(root,...path.split('/'));mkdirSync(dirname(f),{recursive:true});writeFileSync(f,value);
    return {path,role:path.endsWith('.bundle')?'bundle':path==='catalog.bin'?'catalog':'metadata',
      sizeBytes:Buffer.byteLength(value),sha256:sha(value)};
  });
  const review={schemaVersion:'hokmnameh-s06-local-bundle-build-v1',sourceCommit:source,files};
  const path=join(base,'review.json');
  function write(raw=JSON.stringify(review)){writeFileSync(path,raw);return sha(raw);}
  let digest=write();
  function run(override={}){
    return spawnSync(process.execPath,[cli,override.root??root,override.path??path,override.digest??digest,override.source??source],{encoding:'utf8'});
  }
  return {base,root,path,review,data,run,write,update(raw){digest=write(raw)}};
}
function blocked(name,change,reason){
  const f=fixture(),over=change(f)??{};
  const r=f.run(over);
  assert.notEqual(r.status,0,name+' unexpectedly passed');
  assert.match(r.stderr,/^BLOCKED /,name+' did not fail closed');
  if(reason)assert.equal(r.stderr.trim(),'BLOCKED '+reason,name);
}
try{
  const f=fixture(),r=f.run();
  assert.equal(r.status,0,r.stderr);
  const result=JSON.parse(r.stdout);
  assert.equal(result.result,'LOCAL_BUNDLE_BUILD_BYTES_MATCH');
  assert.equal(result.files,4);
  assert.deepEqual(result.roles,{bundle:2,catalog:1,metadata:1});
  assert.equal(result.releaseAccepted,false);
  assert.equal(result.providerVerified,false);
  assert.equal(result.androidArchiveVerified,false);
  blocked('same-size bytes replaced',f=>{writeFileSync(join(f.root,'Android','portrait.bundle'),'bundle-fixture-9')},'file-digest');
  blocked('wrong byte length',f=>{writeFileSync(join(f.root,'catalog.bin'),'wrong')},'size-mismatch');
  blocked('missing bundle',f=>{rmSync(join(f.root,'Android','shared.bundle'))},'tree-mismatch');
  blocked('unexpected bundle',f=>{writeFileSync(join(f.root,'Android','unexpected.bundle'),'new')},'tree-mismatch');
  blocked('unexpected empty directory',f=>{mkdirSync(join(f.root,'unused'))},'tree-mismatch');
  blocked('digest not supplied from same reviewed bytes',f=>({digest:'b'.repeat(64)}),'review-binding');
  blocked('candidate source differs',f=>({source:'b'.repeat(40)}),'review-shape');
  blocked('duplicate JSON key',f=>{f.update(JSON.stringify(f.review).replace('"sourceCommit":','"sourceCommit":"'+source+'","sourceCommit":'))},'review-json');
  for(const path of ['../escape.bundle','/root.bundle','Android/%2e%2e/x.bundle','Android/CON.bundle','Android/LPT1.foo.bundle','Android/sub\\x.bundle']){
    blocked('invalid path '+path,f=>{f.review.files[0].path=path;f.update()},'review-entry');
  }
  blocked('duplicate leaf',f=>{f.review.files[1].path=f.review.files[0].path;f.update()},'review-entry');
  blocked('case alias leaf',f=>{f.review.files[1].path='Android/Portrait.bundle';f.update()},'portable-collision');
  blocked('directory case collision',f=>{f.review.files[1].path='android/shared.bundle';f.update()},'portable-collision');
  blocked('file directory collision',f=>{f.review.files[1].path='Android/portrait.bundle/shared.bundle';f.update()},'portable-collision');
  blocked('role mismatch',f=>{f.review.files[0].role='catalog';f.update()},'review-entry');
  blocked('no catalog',f=>{f.review.files[2].role='metadata';f.review.files[2].path='catalog.json';f.update()},'review-roles');
  blocked('review inside build tree',f=>{const p=join(f.root,'review.json');let digest=f.write();writeFileSync(p,JSON.stringify(f.review));return {path:p,digest}},'review-location');
  blocked('hard-linked file',f=>{linkSync(join(f.root,'Android','portrait.bundle'),join(f.base,'copy'))},'file-type');
  if(process.platform!=='win32'){
    blocked('file symlink to exact bytes',f=>{
      const target=join(f.base,'copy'),file=join(f.root,'Android','portrait.bundle');writeFileSync(target,f.data['Android/portrait.bundle']);
      rmSync(file);symlinkSync(target,file);
    },'path-alias');
    blocked('directory symlink to equivalent tree',f=>{
      const target=join(f.base,'copy');mkdirSync(target);
      for(const path of ['Android/portrait.bundle','Android/shared.bundle'])writeFileSync(join(target,path.split('/')[1]),f.data[path]);
      rmSync(join(f.root,'Android'),{recursive:true});symlinkSync(target,join(f.root,'Android'));
    },'path-alias');
    blocked('root alias',f=>{
      const alternate=join(f.base,'alias','StreamingAssets');mkdirSync(alternate,{recursive:true});
      const alias=join(alternate,'aa');symlinkSync(f.root,alias);return {root:alias};
    },'path-alias');
    blocked('review symlink',f=>{const alias=join(f.base,'review-link.json');symlinkSync(f.path,alias);return {path:alias}},'path-alias');
  }
  console.log('PASS: S06-W01-T01 exact reviewed local bundle/catalog byte set, portable paths and real filesystem file/dir aliases; synthetic builds only ('+passed+' fixtures)');
}finally{rmSync(temp,{recursive:true,force:true})}
