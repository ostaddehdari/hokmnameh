// CI-only transport and database interruption; never target a deployed host.
import assert from 'node:assert/strict';
import http from 'node:http';
import { readFileSync } from 'node:fs';
import { spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import { fileURLToPath } from 'node:url';
import { performance } from 'node:perf_hooks';

assert.ok(process.env.CI === 'true' && process.env.GITHUB_ACTIONS === 'true' &&
  /^POSTGRES_DB=hokmnameh_ci$/m.test(readFileSync('.env', 'utf8')),
  'requires disposable GitHub Actions Compose database');
const source = 'http://127.0.0.1:5080/hokmnameh';
if (process.argv[2] === '--proxy') {
  // Independent child process; its death actually closes the client listener.
  // Forwards only to the isolated runner API, with no URL/body/header logging.
  const proxy = http.createServer((req, res) => {
    const upstream = http.request({
      hostname: '127.0.0.1', port: 5080, path: req.url, method: req.method, headers: req.headers
    }, response => {
      res.writeHead(response.statusCode, response.headers);
      response.pipe(res);
    });
    upstream.on('error', () => {
      if (!res.headersSent) res.writeHead(502);
      res.end();
    });
    req.on('aborted', () => upstream.destroy());
    req.pipe(upstream);
  });
  proxy.listen(Number(process.argv[3] || '0'), '127.0.0.1',
    () => process.send({port: proxy.address().port}));
} else {
  function compose(...args) {
    const r = spawnSync('docker', ['compose', ...args], {encoding:'utf8', timeout: 90000});
    assert.equal(r.status, 0, 'isolated Compose operation failed');
  }
  function rows(sql) {
    const r = spawnSync('docker', ['compose','exec','-T','postgres','sh','-c',
      'exec psql -X -v ON_ERROR_STOP=1 -Atq -U "$POSTGRES_USER" -d "$POSTGRES_DB" -c "$1"', 'sh',sql],
      {encoding:'utf8', timeout:15000});
    assert.equal(r.status,0,'isolated DB assertion failed'); return r.stdout.trim();
  }
  async function proxyStart(port=0) {
    const child=spawn(process.execPath,[fileURLToPath(import.meta.url),'--proxy',String(port)],
      {stdio:['ignore','ignore','ignore','ipc']});
    const timeout=setTimeout(()=>child.kill('SIGKILL'),5000);
    try {
      const message=await Promise.race([once(child,'message'),once(child,'exit').then(()=>{throw new Error('proxy fixture did not start');})]);
      assert.ok(Number.isInteger(message[0].port), 'valid isolated proxy port');
      return {child,port:message[0].port};
    } finally { clearTimeout(timeout); }
  }
  async function proxyStop(instance) {
    if(instance?.child.exitCode===null&&instance.child.signalCode===null) {
      const exited=once(instance.child,'exit');instance.child.kill('SIGKILL');await exited;
    }
  }
  const pause=ms=>new Promise(resolve=>setTimeout(resolve,ms));
  async function status(base,path,method='GET',bearer,body) {
    const options={method,signal:AbortSignal.timeout(20000),headers:{}};
    if(bearer) options.headers.authorization='Bearer '+bearer;
    if(body){options.headers['content-type']='application/json';options.body=JSON.stringify(body);}
    return fetch(base+path,options);
  }
  async function json(base,path,method,bearer,body) {
    const response=await status(base,path,method,bearer,body);
    assert.ok(response.ok,'isolated request rejected');
    return response.json();
  }
  async function waitForReady(wanted) {
    for(let i=0;i<20;i++){
      try{
        const response=await status(source,'/health/ready');
        if(response.status===wanted)return;
      }catch{}
      await pause(400);
    }
    throw new Error('isolated readiness did not converge');
  }
  let proxy=null, databaseStopped=false;
  const start=performance.now();
  try {
    proxy=await proxyStart();
    const via='http://127.0.0.1:'+proxy.port+'/hokmnameh';
    const a=await json(via,'/api/v1/identity/guest','POST');
    const b=await json(via,'/api/v1/identity/guest','POST');
    const created=await json(via,'/api/v1/rooms','POST',a.accessToken,{mode:'free'});
    const room=created.room;
    assert.match(room.id,/^[0-9a-f-]{36}$/i);assert.match(room.code,/^[A-Z0-9]{4,16}$/i);
    const path='/api/v1/rooms/'+room.id;
    const join='/api/v1/rooms/join/'+room.code;
    const snapshot=await json(via,path,'GET',a.accessToken);
    assert.equal(snapshot.room.playerCount,1);
    assert.equal(rows("SELECT count(*) FROM match_participants WHERE match_id='"+room.id+"'"),'1');
    // Negative API tests use synthetic identities and invalid values, never
    // real credentials or another match's confidential content.
    assert.equal((await status(via,path,'GET')).status,401,'no anonymous room read');
    const denied=await status(via,path,'GET',b.accessToken);
    assert.equal(denied.status,400,'foreign seat cannot read room');
    assert.equal((await denied.json()).error,'Not a room member','generic denial, no private payload');
    assert.equal((await status(via,path+'?afterStateVersion=0','GET',b.accessToken)).status,403,'foreign seat cannot resume room');
    assert.equal((await status(via,path+'?afterStateVersion='+encodeURIComponent("0 OR 1=1"),'GET',a.accessToken)).status,400,
      'non-numeric cursor rejected without executing a command');
    const proxyPort=proxy.port;
    await proxyStop(proxy);proxy=null;
    let refused=false;
    try{await status(via,path,'GET',a.accessToken);}catch{refused=true;}
    assert.ok(refused,'actual lost proxy listener breaks transport');
    proxy=await proxyStart(proxyPort);
    const resumed=await json(via,path,'GET',a.accessToken);
    assert.equal(resumed.stateVersion,snapshot.stateVersion);
    assert.equal(resumed.room.playerCount,1);
    console.log('PASS: S12-W02-T02 killed isolated proxy, same endpoint reconnected to exact durable room cursor');
    compose('stop','postgres');databaseStopped=true;
    await waitForReady(503);
    assert.equal((await status(source,'/health/live')).status,200,'liveness remains separate from DB readiness');
    let result=0;
    try{result=(await status(via,join,'POST',b.accessToken)).status;}catch{}
    assert.ok(result===0||result>=500,'loss of DB cannot acknowledge a join');
    const recoverStart=performance.now();
    compose('up','-d','--wait','postgres');databaseStopped=false;
    compose('restart','api');
    await waitForReady(200);
    const recovered=await json(via,path,'GET',a.accessToken);
    assert.equal(recovered.stateVersion,snapshot.stateVersion);
    assert.equal(recovered.room.playerCount,1);
    assert.equal(rows("SELECT count(*) FROM match_participants WHERE match_id='"+room.id+"'"),'1');
    await json(via,join,'POST',b.accessToken);
    assert.equal(rows("SELECT count(*) FROM match_participants WHERE match_id='"+room.id+"'"),'2');
    assert.equal(rows("SELECT count(*) FROM xp_awards_v1 WHERE match_id='"+room.id+"'"),'0');
    assert.equal((await json(via,path,'GET',a.accessToken)).room.playerCount,2);
    console.log(JSON.stringify({work:'S12-W02-T02/S12-W02-T03',status:'PASS',isolated:true,
      dbAndApiRecoveryMs:Math.round(performance.now()-recoverStart),totalMs:Math.round(performance.now()-start),
      proxyLoss:true,dbLoss:true,failedJoinNotApplied:true,rosterOnce:true,xpAwards:0}));
  } finally {
    await proxyStop(proxy);
    if(databaseStopped)compose('up','-d','--wait','postgres');
  }
}
