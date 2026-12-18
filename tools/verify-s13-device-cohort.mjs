// Standalone S13 shape verifier. Underlying cohort reader is also used by
// S06 sidecar validation, but only a final input-set recheck permits output.
import {EvidenceInputSet} from './local-evidence-input-set.mjs';
import {readDeviceCohort,deviceCohortFailureReason} from './device-cohort-evidence.mjs';

try{
  const [commit,artifact,...paths]=process.argv.slice(2);
  const inputs=new EvidenceInputSet();
  const result=await readDeviceCohort(commit,artifact,paths,inputs);
  try{inputs.recheck();}catch{throw new Error('input-set-changed');}
  process.stdout.write(JSON.stringify(result)+'\n');
}catch(error){
  process.stderr.write('BLOCKED '+deviceCohortFailureReason(error)+'\n');
  process.exitCode=1;
}
