import {generateKeyPairSync,sign,createHash} from 'node:crypto';
import {mkdtempSync,writeFileSync,rmSync,realpathSync,renameSync,symlinkSync,linkSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {spawnSync} from 'node:child_process';
import {strict as assert} from 'node:assert';
import {EvidenceInputSet} from './local-evidence-input-set.mjs';

const root=mkdtempSync(join(realpathSync(tmpdir()),'hokm-release-gate-synthetic-'));
const sha=x=>createHash('sha256').update(x).digest('hex');
const now=Math.floor(Date.now()/1000)*1000;
const at=seconds=>new Date(now+1000*seconds).toISOString().replace('.000Z','Z');
const keys=()=>generateKeyPairSync('ed25519');
const policyKey=keys(),reviewKey=keys();
const pem=k=>k.publicKey.export({type:'spki',format:'pem'}).toString();
const file=n=>join(root,n);
const candidate='1'.repeat(40);
const data=Buffer.from('Synthetic gate test artifact, not an APK or release receipt.');
const artifactHash=sha(data);
const policy={schemaVersion:'hokmnameh-release-policy-v1',environment:'production',
  validFrom:at(-7200),validUntil:at(3600),unityEditor:'6000.3.0f1',
  android:{applicationId:'com.fixture.hokm',minVersionCode:1,minTargetApi:34,minDeviceApi:23},
  crash:{minWindowHours:1,minSessions:100,maxCrashRateBps:100},
  maxEvidenceAgeHours:3,recovery:{maxRestoreSeconds:60,maxRecoveryPointSeconds:120},evidencePublicKeyPem:pem(reviewKey)};
const receipt=n=>sha('fixture-receipt-'+n);
const policyBytes=Buffer.from(JSON.stringify(policy));
const evidence={schemaVersion:'hokmnameh-release-evidence-v1',candidateCommit:candidate,environment:'staging',
  policySha256:sha(policyBytes),issuedAt:at(-5),
  android:{applicationId:policy.android.applicationId,unityEditor:policy.unityEditor,versionName:'1.0.0',versionCode:1,
    targetApi:34,apkSha256:artifactHash,releaseSigningVerified:true,signedAt:at(-5500),buildReceiptSha256:receipt('build')},
  crash:{apkSha256:artifactHash,windowStart:at(-5400),windowEnd:at(-1500),sessions:100,crashedSessions:1,receiptSha256:receipt('crash')},
  devices:Array.from({length:4},(_,i)=>({alias:'device-fixture'+i,platform:'android',physical:true,androidApi:34,apkSha256:artifactHash,
    testedAt:at(-1400),installLaunch:true,localPair:true,onlineMatch:true,reconnect:true,backgroundResume:true,receiptSha256:receipt('device'+i)})),
  security:{testedAt:at(-1300),receiptSha256:receipt('security'),permissionIsolation:true,replayResistance:true,rateLimits:true,telemetryReview:true,dependencyReview:true},
  recovery:{backupSha256:receipt('backup'),restoreReceiptSha256:receipt('restore'),rollbackReceiptSha256:receipt('rollback'),
    encryptedOffHostVerified:true,isolatedRestore:true,migrationLedgerVerified:true,rollbackReadinessVerified:true,
    recoveryPointAt:at(-1260),simulatedFailureAt:at(-1200),restoredAt:at(-1160),rollbackVerifiedAt:at(-1100),
    restoreDurationSeconds:40,rollbackImageDigest:'sha256:'+receipt('image')}};
function writeEvidence(value,wrong=false){
  const bytes=Buffer.from(typeof value==='string'?value:JSON.stringify(value));writeFileSync(file('evidence.json'),bytes);
  writeFileSync(file('evidence.sig'),sign(null,bytes,(wrong?policyKey:reviewKey).privateKey));
}
function check(value,expected,wrong=false,commit=candidate,artifact=data){
  writeEvidence(value,wrong);
  writeFileSync(file('fixture.apk'),artifact);
  const r=spawnSync(process.execPath,['tools/verify-release-evidence.mjs',commit,file('policy.json'),file('policy.sig'),
    file('trust.pem'),file('evidence.json'),file('evidence.sig'),file('fixture.apk')],{encoding:'utf8',timeout:10000});
  const out=JSON.parse((r.status===0?r.stdout:r.stderr).trim());
  assert.equal(r.status===0,expected==='EVIDENCE_ACCEPTED');
  assert.equal(r.status===0?out.status:out.reason,expected);
  if(expected==='EVIDENCE_ACCEPTED'){
    assert.equal(out.scope,'staging-apk-only');
    assert.equal(out.observedRecoveryElapsedSeconds,40);
    assert.equal(out.usableBeforeUtc,new Date(Math.min(Date.parse(policy.validUntil),Date.parse(evidence.android.signedAt)+policy.maxEvidenceAgeHours*3600000)).toISOString());
  }
  // No raw signature, key, synthetic policy or fixture artifact contents printed.
  console.log('PASS: synthetic release evidence gate '+expected);
}
const bundleData=Buffer.from('Synthetic bundle digest fixture; not an AAB.');
const binding={schemaVersion:'hokmnameh-release-bundle-binding-v1',candidateCommit:candidate,
  policySha256:sha(policyBytes),evidenceSha256:sha(Buffer.from(JSON.stringify(evidence))),
  apkSha256:artifactHash,aabSha256:sha(bundleData),applicationId:evidence.android.applicationId,
  versionCode:evidence.android.versionCode,versionName:evidence.android.versionName,
  targetApi:evidence.android.targetApi,unityEditor:evidence.android.unityEditor,reviewedAt:at(-1),
  bundleSignatureVerified:true,installedApkDerivedFromBundle:true,approvedEndpointBindingVerified:true,
  sourceMatchVerified:true,bindingReceiptSha256:receipt('bundle-binding')};
function checkPair(value,expected,{wrong=false,bundle=bundleData,evidenceValue=evidence}={}){
  writeEvidence(evidenceValue);
  writeFileSync(file('fixture.apk'),data);
  writeFileSync(file('fixture.aab'),bundle);
  const bytes=Buffer.from(typeof value==='string'?value:JSON.stringify(value));
  writeFileSync(file('binding.json'),bytes);
  writeFileSync(file('binding.sig'),sign(null,bytes,(wrong?policyKey:reviewKey).privateKey));
  const r=spawnSync(process.execPath,['tools/verify-release-evidence.mjs',candidate,file('policy.json'),file('policy.sig'),
    file('trust.pem'),file('evidence.json'),file('evidence.sig'),file('fixture.apk'),file('fixture.aab'),file('binding.json'),file('binding.sig')],
    {encoding:'utf8',timeout:10000});
  const out=JSON.parse((r.status===0?r.stdout:r.stderr).trim());
  assert.equal(r.status===0,expected==='CANDIDATE_PAIR_EVIDENCE_ACCEPTED');
  assert.equal(r.status===0?out.status:out.reason,expected);
  if(r.status===0){
    assert.equal(out.scope,'exact-aab-with-tested-derived-apk');
    assert.equal(out.aabSha256,sha(bundle));
    assert.equal(out.apkSha256,artifactHash);
    assert.equal(out.bindingSha256,sha(bytes));
    assert.equal(out.usableBeforeUtc,new Date(Math.min(Date.parse(policy.validUntil),Date.parse(evidence.android.signedAt)+policy.maxEvidenceAgeHours*3600000)).toISOString());
  }
  console.log('PASS: synthetic release bundle binding '+expected);
}
try{
  writeFileSync(file('policy.json'),policyBytes);
  writeFileSync(file('policy.sig'),sign(null,policyBytes,policyKey.privateKey));
  writeFileSync(file('trust.pem'),pem(policyKey));
  check(evidence,'EVIDENCE_ACCEPTED');
  check(evidence,'evidence_signature',true);
  check(evidence,'evidence_scope',false,'2'.repeat(40));
  check({...evidence,devices:evidence.devices.slice(0,3)},'four_devices_required');
  check({...evidence,devices:[evidence.devices[0],evidence.devices[0],...evidence.devices.slice(2)]},'device_acceptance');
  check({...evidence,crash:{...evidence.crash,crashedSessions:2}},'crash_acceptance');
  check({...evidence,security:{...evidence.security,permissionIsolation:false}},'security_acceptance');
  check({...evidence,recovery:{...evidence.recovery,restoreDurationSeconds:61}},'recovery_acceptance');
  check(evidence,'android_evidence_rejected',false,candidate,Buffer.from('different synthetic artifact'));
  // Signing malformed or ambiguous documents does not make them acceptable.
  check(JSON.stringify(evidence).replace('"sessions":100','"sessions":1,"sessions":100'),'evidence_duplicate_json_key');
  check(JSON.stringify(evidence).replace('"sessions":100','"se\\u0073sions":1,"sessions":100'),'evidence_duplicate_json_key');
  check({...evidence,recovery:{...evidence.recovery,restoredAt:at(-1100),restoreDurationSeconds:40}},'recovery_acceptance');
  check({...evidence,devices:evidence.devices.map((x,i)=>i===0?{...x,receiptSha256:evidence.devices[1].receiptSha256}:x)},'device_acceptance');
  check({...evidence,android:{...evidence.android,signedAt:at(-7300)}},'android_build_time');
  // Even correctly signed cross-category duplicates must not stand for independent receipts.
  check({...evidence,crash:{...evidence.crash,receiptSha256:evidence.android.buildReceiptSha256}},'evidence_receipt_reused');
  check({...evidence,devices:evidence.devices.map((x,i)=>i===0?{...x,receiptSha256:evidence.crash.receiptSha256}:x)},'evidence_receipt_reused');
  check({...evidence,security:{...evidence.security,receiptSha256:evidence.devices[0].receiptSha256}},'evidence_receipt_reused');
  check({...evidence,recovery:{...evidence.recovery,restoreReceiptSha256:evidence.security.receiptSha256}},'evidence_receipt_reused');
  check({...evidence,recovery:{...evidence.recovery,rollbackReceiptSha256:evidence.recovery.restoreReceiptSha256}},'evidence_receipt_reused');
  console.log('PASS: S12-W03-T03 cross-category receipt identity fence; synthetic only');
  checkPair(binding,'CANDIDATE_PAIR_EVIDENCE_ACCEPTED');
  checkPair(binding,'bundle_binding_signature',{wrong:true});
  checkPair(binding,'bundle_binding_scope',{bundle:Buffer.from('different bundle')});
  checkPair({...binding,apkSha256:receipt('wrong')},'bundle_binding_scope');
  checkPair({...binding,aabSha256:artifactHash},'bundle_binding_scope',{bundle:data});
  checkPair({...binding,versionCode:2},'bundle_binding_scope');
  checkPair({...binding,installedApkDerivedFromBundle:false},'bundle_binding_acceptance');
  checkPair({...binding,approvedEndpointBindingVerified:false},'bundle_binding_acceptance');
  checkPair({...binding,bundleSignatureVerified:false},'bundle_binding_acceptance');
  checkPair({...binding,sourceMatchVerified:false},'bundle_binding_acceptance');
  checkPair({...binding,reviewedAt:at(600)},'bundle_binding_time');
  checkPair({...binding,reviewedAt:at(-6)},'bundle_binding_time');
  checkPair({...binding,bindingReceiptSha256:evidence.devices[0].receiptSha256},'bundle_binding_receipt_reused');
  checkPair({...binding,bindingReceiptSha256:evidence.recovery.backupSha256},'bundle_binding_receipt_reused');
  checkPair(binding,'bundle_binding_scope',{evidenceValue:{...evidence,issuedAt:at(-4)}});
  checkPair(JSON.stringify(binding).replace('"versionCode":1','"versionCode":2,"versionCode":1'),'bundle_binding_duplicate_json_key');
  console.log('PASS: S12-W03-T03 exact AAB and tested derived APK signed release gate; synthetic only');
  // Actual local file identities, not mock stat responses. Replacing a
  // named input with identical bytes still retires the captured set.
  const snapshotFile=file('named-input'),otherFile=file('named-other'),replacement=file('same-byte-replacement');
  writeFileSync(snapshotFile,'same bytes');writeFileSync(otherFile,'other bytes');
  const snapshot=new EvidenceInputSet();
  assert.equal(snapshot.capture(snapshotFile,1024,true).sha256,sha('same bytes'));
  snapshot.capture(otherFile,1024);snapshot.recheck();
  assert.throws(()=>snapshot.capture(snapshotFile,1024),e=>e.code==='alias');
  writeFileSync(replacement,'same bytes');renameSync(replacement,snapshotFile);
  assert.throws(()=>snapshot.recheck(),e=>e.code==='changed');
  const changed=new EvidenceInputSet();changed.capture(snapshotFile,1024);changed.capture(otherFile,1024);
  writeFileSync(otherFile,'alter bytes');
  assert.throws(()=>changed.recheck(),e=>e.code==='changed');
  writeEvidence(evidence);writeFileSync(file('fixture.apk'),data);
  function inputPathCheck(artifact,policySignature,expected){
    const r=spawnSync(process.execPath,['tools/verify-release-evidence.mjs',candidate,file('policy.json'),policySignature,
      file('trust.pem'),file('evidence.json'),file('evidence.sig'),artifact],{encoding:'utf8',timeout:10000});
    assert.notEqual(r.status,0);assert.equal(JSON.parse(r.stderr).reason,expected);
  }
  const hard=file('hardlinked-artifact');
  linkSync(file('fixture.apk'),hard);
  inputPathCheck(file('fixture.apk'),file('policy.sig'),'artifact_size');
  rmSync(hard);
  if(process.platform!=='win32'){
    const artifactAlias=file('apk-alias'),signatureAlias=file('sig-alias');
    symlinkSync(file('fixture.apk'),artifactAlias);symlinkSync(file('policy.sig'),signatureAlias);
    inputPathCheck(artifactAlias,file('policy.sig'),'artifact_size');
    inputPathCheck(file('fixture.apk'),signatureAlias,'input_not_regular_file');
  }
  console.log('PASS: S13-W02-T01/T02/T03 complete named release input set recheck, same-byte replacement and real file aliases; synthetic only');
  const ambiguousPolicy=Buffer.from(JSON.stringify(policy).replace('"minSessions":100','"minSessions":1,"minSessions":100'));
  writeFileSync(file('policy.json'),ambiguousPolicy);writeFileSync(file('policy.sig'),sign(null,ambiguousPolicy,policyKey.privateKey));
  check({...evidence,policySha256:sha(ambiguousPolicy)},'policy_duplicate_json_key');
  console.log('PASS: S12-W03-T03 signed release gate ambiguity, elapsed RTO, distinct receipts and receipt expiry; synthetic only');
}finally{rmSync(root,{recursive:true,force:true});}
