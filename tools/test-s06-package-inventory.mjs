import {createHash} from 'node:crypto';
import {mkdtempSync,mkdirSync,writeFileSync,rmSync,renameSync,symlinkSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {spawnSync} from 'node:child_process';
const root=mkdtempSync(join(tmpdir(),'hokm-s06-package-fixture-'));
try{
  const project=join(root,'unity'),pkg=join(project,'Packages'),settings=join(project,'ProjectSettings');
  mkdirSync(pkg,{recursive:true});mkdirSync(settings,{recursive:true});
  const manifestPath=join(pkg,'manifest.json'),lockPath=join(pkg,'packages-lock.json'),pvPath=join(settings,'ProjectVersion.txt'),receiptPath=join(root,'receipt.json');
  const ui='com.unity.ugui',addr='com.unity.addressables',tmp='com.unity.textmeshpro';
  const baseManifest={dependencies:{[ui]:'2.0.0',[addr]:'2.10.3'}};
  const baseLock={dependencies:{[ui]:{version:'2.0.0',depth:0,source:'builtin',dependencies:{}},
    [addr]:{version:'2.10.3',depth:0,source:'registry',url:'https://packages.unity.com',dependencies:{}}}};
  const hash=s=>createHash('sha256').update(s).digest('hex');
  const baseReceipt={schemaVersion:'hokmnameh-s06-package-inventory-v1',editorVersion:'6000.3.0f1',
    observedAtUtc:new Date(Date.now()-1000).toISOString().replace(/\.\d{3}Z$/,'Z'),uiType:true,tmpType:true,addressablesType:true,
    packages:[{name:ui,version:'2.0.0',source:'BuiltIn'},{name:addr,version:'2.10.3',source:'Registry'}]};
  const core='com.hokmnameh.core',module='com.unity.modules.ui',bridge='com.unity.scriptablebuildpipeline',shared='com.unity.collections';
  const coreDir=join(pkg,core);mkdirSync(coreDir);writeFileSync(join(coreDir,'package.json'),JSON.stringify({name:core,version:'0.1.0'}));
  const reg=(version,depth,dependencies={})=>({version,depth,source:'registry',url:'https://packages.unity.com',dependencies});
  function wire(m,l){
    m.dependencies[module]='1.0.0';l.dependencies[module]={version:'1.0.0',depth:0,source:'builtin',dependencies:{}};
    l.dependencies[ui].dependencies[module]='1.0.0';
    l.dependencies[addr].dependencies[bridge]='2.1.0';l.dependencies[bridge]=reg('2.2.0',1,{[shared]:'1.0.0'});
    l.dependencies[shared]=reg('1.0.0',2);
  }
  const cases=[
    ['PACKAGE_INVENTORY_SHAPE_VALID',()=>{}],
    ['manifest-dependencies',m=>delete m.dependencies[addr]],
    ['manifest-dependencies',m=>m.dependencies[addr]='latest'],
    ['manifest-source',m=>m.enableLockFile=false],
    ['manifest-source',m=>m.scopedRegistries=[{name:'fixture'}]],
    ['package-resolution',(_m,l)=>l.dependencies[addr].version='2.9.0'],
    ['package-resolution',(_m,l)=>l.dependencies[addr].depth=1],
    ['package-resolution',(_m,l)=>l.dependencies[addr].url='https://invalid.example'],
    ['package-resolution',(_m,l)=>delete l.dependencies[addr]],
    ['inventory-binding',(_m,_l,r)=>r.editorVersion='6000.3.1f1'],
    ['inventory-binding',(_m,_l,r)=>r.lockSha256='0'.repeat(64)],
    ['inventory-shape',(_m,_l,r)=>r.observedAtUtc='2099-01-01T00:00:00Z'],
    ['registered-package',(_m,_l,r)=>r.packages[1].source='Git'],
    ['registered-package',(_m,_l,r)=>r.packages[1]=structuredClone(r.packages[0])],
    ['type-availability',(_m,_l,r)=>r.tmpType=false],
    ['type-availability',(_m,_l,r)=>r.addressablesType=false],
    ['PACKAGE_INVENTORY_SHAPE_VALID',(m,l,r)=>{
      m.dependencies[tmp]='3.0.9';l.dependencies[tmp]={version:'3.0.9',depth:0,source:'registry',url:'https://packages.unity.com',dependencies:{}};
      r.packages.push({name:tmp,version:'3.0.9',source:'Registry'});
    }],
    ['package-resolution',(_m,l)=>l.dependencies[tmp]={version:'3.0.9',depth:1,source:'registry',url:'https://packages.unity.com',dependencies:{}}],
    ['PACKAGE_INVENTORY_SHAPE_VALID',(m,l)=>wire(m,l)],
    ['PACKAGE_INVENTORY_SHAPE_VALID',(m,l)=>{wire(m,l);l.dependencies[core]={version:'file:'+core,depth:0,source:'embedded',dependencies:{}};}],
    ['graph-direct',(m,l)=>{wire(m,l);l.dependencies[module].version='1.0.1';}],
    ['graph-dependency',(m,l)=>{wire(m,l);delete l.dependencies[shared];}],
    ['graph-source',(m,l)=>{wire(m,l);l.dependencies[bridge].url='https://invalid.example';}],
    ['graph-source',(m,l)=>{wire(m,l);l.dependencies[bridge].source='git';}],
    ['graph-manifest-source',(m,l)=>{m.dependencies['com.other.extra']='file:external';l.dependencies['com.other.extra']=reg('1.0.0',0);}],
    ['graph-version-conflict',(m,l)=>{wire(m,l);l.dependencies[bridge].version='2.0.0';}],
    ['graph-version-conflict',(m,l)=>{wire(m,l);l.dependencies[bridge].version='3.0.0';}],
    ['graph-unreachable',(m,l)=>{wire(m,l);l.dependencies['com.unity.unused']=reg('1.0.0',1);}],
    ['graph-depth',(m,l)=>{wire(m,l);l.dependencies[shared].depth=1;}],
    ['graph-cycle',(m,l)=>{wire(m,l);l.dependencies[shared].dependencies[addr]='2.10.3';}],
    ['graph-embedded',(m,l)=>{wire(m,l);l.dependencies[core]={version:'file:../elsewhere',depth:0,source:'embedded',dependencies:{}};}],
    ['graph-source',(m,l)=>{wire(m,l);l.dependencies[bridge]={version:'2.2.0',depth:1,source:'embedded',dependencies:{}};}],
    ['manifest-source',m=>m.enableLockFile='false']
  ];
  for(const [expected,edit] of cases){
    const m=structuredClone(baseManifest),l=structuredClone(baseLock),r=structuredClone(baseReceipt);
    edit(m,l,r);const mb=JSON.stringify(m),lb=JSON.stringify(l);
    r.manifestSha256??=hash(mb);r.lockSha256??=hash(lb);
    writeFileSync(manifestPath,mb);writeFileSync(lockPath,lb);writeFileSync(pvPath,'m_EditorVersion: 6000.3.0f1\n');writeFileSync(receiptPath,JSON.stringify(r));
    const result=spawnSync(process.execPath,['tools/verify-s06-package-inventory.mjs',project,receiptPath],{encoding:'utf8'});
    const valid=expected==='PACKAGE_INVENTORY_SHAPE_VALID'?
      result.status===0&&JSON.parse(result.stdout).result===expected&&
        JSON.parse(result.stdout).fullRegisteredMetadataObserved===false&&JSON.parse(result.stdout).registeredGraph===null&&
        JSON.parse(result.stdout).recordedGraph.requiresIndependentResolutionReview===true&&
        JSON.parse(result.stdout).recordedGraph.recordedNodes===Object.keys(l.dependencies).length&&
        (!l.dependencies[bridge]||JSON.parse(result.stdout).recordedGraph.versionDifferences.some(x=>
          x.dependency===bridge&&x.requested==='2.1.0'&&x.resolved==='2.2.0')):
      result.status===1&&result.stderr.trim()==='BLOCKED '+expected;
    if(!valid)throw Error('synthetic package inventory unexpected: '+expected+' '+result.stderr);
    console.log('PASS: synthetic package inventory '+expected);
  }
  // V2 reports every actual registered package and exact declared edges.
  // V1 remains valid as a recorded-only receipt and never reports this coverage.
  const v2cases=[
    ['PACKAGE_INVENTORY_SHAPE_VALID',()=>{}],
    ['PACKAGE_INVENTORY_SHAPE_VALID',(_r,l)=>l.dependencies[core]={version:'file:'+core,depth:0,source:'embedded',dependencies:{}}],
    ['registered-core',r=>r.coreManifestSha256='0'.repeat(64)],
    ['registered-graph',r=>r.registeredPackages.pop()],
    ['registered-graph',r=>r.registeredPackages[2]=structuredClone(r.registeredPackages[1])],
    ['registered-graph',r=>r.registeredPackages[2].name='com.unity.unreviewed'],
    ['registered-version-source',r=>r.registeredPackages.find(p=>p.name===core).version='0.2.0'],
    ['registered-version-source',r=>r.registeredPackages.find(p=>p.name===bridge).source='Git'],
    ['registered-version-source',r=>r.registeredPackages.find(p=>p.name===bridge).version='2.1.0'],
    ['registered-edges',r=>r.registeredPackages.find(p=>p.name===bridge).dependencies=[]],
    ['registered-edges',r=>r.registeredPackages.find(p=>p.name===addr).dependencies[0].version='2.2.0'],
    ['registered-edges',r=>r.registeredPackages.find(p=>p.name===addr).dependencies[0].name='com.unity.unknown'],
    ['registered-edges',r=>r.registeredPackages.find(p=>p.name===ui).dependencies.push({name:module,version:'1.0.0'})],
    ['inventory-shape',r=>delete r.registeredPackages]
  ];
  for(const [expected,edit] of v2cases){
    const m=structuredClone(baseManifest),l=structuredClone(baseLock),r=structuredClone(baseReceipt);
    wire(m,l);r.schemaVersion='hokmnameh-s06-package-inventory-v2';
    r.coreManifestSha256=hash(JSON.stringify({name:core,version:'0.1.0'}));
    r.registeredPackages=Object.entries(l.dependencies).map(([name,e])=>({name,version:e.version,source:e.source==='registry'?'Registry':'BuiltIn',
      dependencies:Object.entries(e.dependencies).map(([name,version])=>({name,version}))}));
    r.registeredPackages.push({name:core,version:'0.1.0',source:'Embedded',dependencies:[]});
    edit(r,l);
    const mb=JSON.stringify(m),lb=JSON.stringify(l);r.manifestSha256=hash(mb);r.lockSha256=hash(lb);
    writeFileSync(manifestPath,mb);writeFileSync(lockPath,lb);writeFileSync(receiptPath,JSON.stringify(r));
    const result=spawnSync(process.execPath,['tools/verify-s06-package-inventory.mjs',project,receiptPath],{encoding:'utf8'});
    const valid=expected==='PACKAGE_INVENTORY_SHAPE_VALID'?
      result.status===0&&JSON.parse(result.stdout).fullRegisteredMetadataObserved===true&&
      JSON.parse(result.stdout).registeredGraph.registeredMetadataMatchesRecordedGraph===true&&
      JSON.parse(result.stdout).registeredGraph.observedPackages===6&&JSON.parse(result.stdout).registeredGraph.observedEdges===3:
      result.status===1&&result.stderr.trim()==='BLOCKED '+expected;
    if(!valid)throw Error('synthetic registered graph unexpected: '+expected+' '+result.stderr+' '+result.stdout);
    console.log('PASS: synthetic registered graph '+expected);
  }
  console.log('PASS: S06-W01-T01 full registered package metadata and embedded manifest binding; synthetic only');
  // Use real temporary filesystem aliases, not simulated path strings.
  // Restore a valid ordinary v1 receipt before testing each path.
  const mb=JSON.stringify(baseManifest),lb=JSON.stringify(baseLock),r={...baseReceipt,manifestSha256:hash(mb),lockSha256:hash(lb)};
  writeFileSync(manifestPath,mb);writeFileSync(lockPath,lb);writeFileSync(receiptPath,JSON.stringify(r));
  const run=()=>spawnSync(process.execPath,['tools/verify-s06-package-inventory.mjs',project,receiptPath],{encoding:'utf8'});
  if(run().status!==0)throw Error('regular package fixture unexpectedly blocked');
  // CI Linux permits file links and directory links. Windows environments
  // may need link creation rights; this explicit test reports that separately.
  function alias(path,expected,type){
    const moved=path+'.real-fixture';renameSync(path,moved);
    try{
      symlinkSync(moved,path,type);
      const result=run();
      if(result.status!==1||result.stderr.trim()!=='BLOCKED '+expected)
        throw Error('local alias unexpectedly allowed: '+expected+' '+result.stderr);
    }finally{rmSync(path,{force:true});renameSync(moved,path);}
  }
  alias(manifestPath,'manifest-file','file');
  alias(lockPath,'lock-file','file');
  alias(pvPath,'project-version','file');
  alias(receiptPath,'inventory-file','file');
  alias(pkg,'project-directory','dir');
  alias(settings,'project-directory','dir');
  if(run().status!==0)throw Error('ordinary paths not restored');
  console.log('PASS: S06-W01-T01 real local metadata file and directory symlink rejection; synthetic only');
  // Deterministically replace or change the manifest after its first read,
  // while the verifier reads a later fixture. The preload is used only in
  // this isolated test process; production verifier has no mutation hook.
  const preload=join(root,'mutate-later.cjs');
  writeFileSync(preload,`const fs=require('node:fs');
const {syncBuiltinESMExports}=require('node:module');
const original=fs.lstatSync;let changed=false;
fs.lstatSync=function(path,...args){
  if(!changed&&path===process.env.HOKM_FIXTURE_TRIGGER){
    changed=true;
    const target=process.env.HOKM_FIXTURE_MANIFEST;
    if(process.env.HOKM_FIXTURE_MODE==='replace'){
      fs.writeFileSync(target+'.new',fs.readFileSync(target));fs.renameSync(target+'.new',target);
    }else fs.appendFileSync(target,'\\n');
  }
  return original.call(this,path,...args);
};
syncBuiltinESMExports();`);
  for(const mode of ['replace','change']){
    const result=spawnSync(process.execPath,['--require',preload,'tools/verify-s06-package-inventory.mjs',project,receiptPath],
      {encoding:'utf8',env:{...process.env,HOKM_FIXTURE_TRIGGER:receiptPath,HOKM_FIXTURE_MANIFEST:manifestPath,HOKM_FIXTURE_MODE:mode}});
    writeFileSync(manifestPath,mb);
    if(result.status!==1||result.stderr.trim()!=='BLOCKED inputs-changed')
      throw Error('concurrent metadata '+mode+' not blocked: '+result.stderr+' '+result.stdout);
  }
  if(run().status!==0)throw Error('regular inputs not restored after change fixture');
  console.log('PASS: S06-W01-T01 full named metadata set rechecked against real file changes and same-byte replacement; synthetic only');
  rmSync(lockPath);
  const missing=spawnSync(process.execPath,['tools/verify-s06-package-inventory.mjs',project,receiptPath],{encoding:'utf8'});
  if(missing.status!==1||missing.stderr.trim()!=='BLOCKED lock-file')throw Error('missing lock not blocked');
  console.log('PASS: S06-W01-T01 full recorded package graph source, edge, depth, version and cycle checks; synthetic only');
  console.log('PASS: S06-W01-T01 exact package inventory binding, lock, registry and type availability; synthetic only');
}finally{rmSync(root,{recursive:true,force:true});}
