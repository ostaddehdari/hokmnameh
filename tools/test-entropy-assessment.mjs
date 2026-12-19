import assert from "node:assert/strict";
import {createHash} from "node:crypto";

// Synthetic, public strings only. No real shuffle, secret, seed or network.
// A valid visible commit has no information about omitted attempt metadata.
const digest = value => createHash("sha256").update(value).digest("hex");
const visible = Object.freeze({attempt:"example-visible", opening:"public-fixture", commitment:digest("public-fixture")});
const verified = row => digest(row.opening) === row.commitment;
const complete = [{attempt:visible.attempt, terminal:"closed"}];
const incompleteView = [{attempt:"example-other", terminal:"interrupted"}, ...complete];
const revealFrom = history => history.filter(a=>a.terminal==="closed").map(a=>a.attempt===visible.attempt?visible:null);
assert.deepEqual(revealFrom(complete),revealFrom(incompleteView));
assert.ok(verified(visible));
assert.ok(!verified({...visible, opening:"altered-public-fixture"}));
const reconcile=(anchored,reported)=>{
  const valid=new Set(["closed","interrupted","pending"]);
  if(new Set(anchored).size!==anchored.length || reported.some(r=>!valid.has(r.terminal)) ||
      new Set(reported.map(r=>r.attempt)).size!==reported.length ||
      reported.some(r=>!anchored.includes(r.attempt)))return "invalid";
  return anchored.every(a=>reported.some(r=>r.attempt===a))?"covered":"unknown";
};
assert.equal(reconcile([visible.attempt],complete),"covered");
assert.equal(reconcile(["example-other",visible.attempt],complete),"unknown");
assert.equal(reconcile(["example-other",visible.attempt],incompleteView),"covered");
assert.equal(reconcile([visible.attempt], [...complete,...complete]),"invalid");
assert.equal(reconcile(["example-other",visible.attempt],[{attempt:"example-other",terminal:"pending"},...complete]),"covered");
console.log("PASS: observed commit/reveal cannot establish complete attempt history; independent intake distinguishes coverage (synthetic only).");
