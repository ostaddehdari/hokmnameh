// Actual local API load/reconnect with unique synthetic accounts. CI only.
// Every client binds its own local loopback source address; no forwarded header
// or rate-limiter bypass. A fresh TCP connection is used for every request.
import assert from 'node:assert/strict';
import http from 'node:http';
import os from 'node:os';
import {readFileSync} from 'node:fs';
import {execFile,execFileSync} from 'node:child_process';
import {promisify} from 'node:util';
import {performance} from 'node:perf_hooks';

assert.ok(process.env.CI==='true'&&process.env.GITHUB_ACTIONS==='true'&&
  process.env.HOKM_CI_LOAD==='true'&&/^Host=127\.0\.0\.1;.*Database=hokmnameh_ci;/.test(process.env.ConnectionStrings__Postgres||''),
  'requires disposable CI PostgreSQL and explicit load flag');
const pid=Number(process.env.HOKM_CI_API_PID);
const dbContainer=process.env.HOKM_CI_POSTGRES_CONTAINER;
assert.ok(Number.isInteger(pid)&&pid>1&&/^[a-f0-9]{12,64}$/.test(dbContainer||''),'isolated fixture process and database');
const exec=promisify(execFile),hz=Number(execFileSync('getconf',['CLK_TCK'],{encoding:'utf8'}));
const tiers=[100,500,1000,4000],clients=[],concurrency=64;
const p95=values=>values.slice().sort((a,b)=>a-b)[Math.ceil(values.length*.95)-1];
const fixed=v=>Math.round(v*100)/100;
function descriptiveP95Interval(values){
  // Deterministic percentile bootstrap within this synthetic run; observations
  // share a runner, so this is descriptive, not a production confidence claim.
  let seed=(values.length*2654435761)>>>0;
  const next=()=>{seed=(Math.imul(seed,1664525)+1013904223)>>>0;return seed/4294967296;};
  const estimates=[];
  for(let sample=0;sample<160;sample++){
    const resample=Array.from({length:values.length},()=>values[Math.floor(next()*values.length)]);
    estimates.push(p95(resample));
  }
  estimates.sort((a,b)=>a-b);
  return [fixed(estimates[3]),fixed(estimates[156])];
}
function reconnectWilson95(success,total){
  const p=success/total,z=1.959963984540054,den=1+z*z/total;
  const mid=(p+z*z/(2*total))/den;
  const half=z*Math.sqrt(p*(1-p)/total+z*z/(4*total*total))/den;
  return [Number(Math.max(0,mid-half).toFixed(5)),Number(Math.min(1,mid+half).toFixed(5))];
}
const source=i=>'127.77.'+Math.floor((i+1)/254)+'.'+((i+1)%254+1);
function request(client,path,method='GET',body){
  return new Promise((resolve,reject)=>{
    const payload=body===undefined?null:JSON.stringify(body);
    const headers={};
    if(client.access)headers.Authorization='Bearer '+client.access;
    if(payload!==null){headers['Content-Type']='application/json';headers['Content-Length']=Buffer.byteLength(payload);}
    const start=performance.now();
    const req=http.request({host:'127.0.0.1',port:5084,localAddress:client.ip,agent:false,
      path:'/hokmnameh'+path,method,headers,timeout:20000},res=>{
      const chunks=[];let bytes=0;
      res.on('data',chunk=>{bytes+=chunk.length;if(bytes>256*1024)req.destroy(new Error('oversized test response'));else chunks.push(chunk);});
      res.on('end',()=>{
        if((res.statusCode??0)<200||(res.statusCode??0)>=300){reject(new Error(method+' request rejected: '+res.statusCode));return;}
        try{resolve({data:JSON.parse(Buffer.concat(chunks).toString('utf8')),ms:performance.now()-start,bytes});}
        catch{reject(new Error('invalid test response'));}
      });
      res.on('error',()=>reject(new Error('test response stream failed')));
    });
    req.on('timeout',()=>req.destroy(new Error('test request timed out')));
    req.on('error',()=>reject(new Error('test transport failed')));
    req.end(payload??undefined);
  });
}
async function parallel(items,degree,work){
  let index=0;
  await Promise.all(Array.from({length:Math.min(degree,items.length)},async()=>{
    while(index<items.length){const i=index++;await work(items[i],i);}
  }));
}
function proc(){
  const stat=readFileSync('/proc/'+pid+'/stat','utf8');
  const fields=stat.slice(stat.lastIndexOf(')')+2).split(' ');
  const rss=Number(readFileSync('/proc/'+pid+'/status','utf8').match(/^VmRSS:\s+(\d+)\s+kB$/m)?.[1]);
  assert.ok(Number.isFinite(rss),'API process RSS');
  return {cpu:(Number(fields[11])+Number(fields[12]))/hz,rss};
}
async function dbSample(){
  const {stdout}=await exec('docker',['exec',dbContainer,'psql','-X','-U','hokm_ci','-d','hokmnameh_ci','-Atqc',
    "SELECT count(*)::text||'|'||count(*) FILTER(WHERE state='active')::text FROM pg_stat_activity WHERE datname='hokmnameh_ci' AND application_name='hokmnameh-load-fixture'"],{timeout:10000});
  const values=stdout.trim().split('|').map(Number);
  assert.ok(values.length===2&&values.every(Number.isInteger),'isolated pool sample');return {total:values[0],active:values[1]};
}
const beginning=performance.now();
for(const tier of tiers){
  const setupStart=performance.now(),newClients=Array.from({length:tier-clients.length},(_,i)=>({ip:source(clients.length+i)}));
  await parallel(newClients,concurrency,async c=>{
    const {data}=await request(c,'/api/v1/identity/guest','POST');
    assert.ok(typeof data.accessToken==='string'&&data.accessToken.length>20&&typeof data.accountId==='string','synthetic session');
    c.access=data.accessToken;c.account=data.accountId;
  });
  const groups=Array.from({length:newClients.length/4},(_,i)=>newClients.slice(i*4,i*4+4));
  await parallel(groups,24,async group=>{
    const {data:created}=await request(group[0],'/api/v1/rooms','POST',{mode:'free'});
    const room=created.room;
    assert.ok(typeof room.id==='string'&&typeof room.code==='string','authorized synthetic room');
    for(let seat=0;seat<4;seat++){
      const c=group[seat];c.room=room.id;c.seat=seat;
      if(seat>0){
        const {data:joined}=await request(c,'/api/v1/rooms/join/'+room.code,'POST');
        assert.equal(joined.seat,seat,'unique original seat');
        assert.equal(joined.room.id,room.id,'exact synthetic room');
      }
    }
  });
  clients.push(...newClients);
  assert.equal(new Set(clients.map(c=>c.account)).size,tier,'distinct synthetic accounts');
  const setupMs=performance.now()-setupStart;
  const cpuStart=proc(),start=performance.now();
  let done=false,peakRss=cpuStart.rss,peakDb=0,peakActive=0,samples=0,sampleError=false;
  const monitor=(async()=>{
    do{
      try{const d=await dbSample();peakDb=Math.max(peakDb,d.total);peakActive=Math.max(peakActive,d.active);
        peakRss=Math.max(peakRss,proc().rss);samples++;}
      catch{sampleError=true;}
      if(!done)await new Promise(r=>setTimeout(r,200));
    }while(!done);
  })();
  const initial=[],resumed=[];let reconnect=0,bytes=0;
  function check(c,data){
    assert.equal(data.room.id,c.room,'correct authorized room');
    assert.equal(data.game.yourSeat,c.seat,'private original seat');
    assert.ok(Array.isArray(data.game.hand)&&data.game.hand.length<=13&&Number.isSafeInteger(data.stateVersion),'seat view and cursor');
  }
  try{
    await parallel(clients,concurrency,async c=>{
      const r=await request(c,'/api/v1/rooms/'+c.room);check(c,r.data);c.cursor=r.data.stateVersion;initial.push(r.ms);bytes+=r.bytes;
    });
    await parallel(clients,concurrency,async c=>{
      // New socket and last observed cursor; background timeouts may advance
      // the current version, never return an older or a foreign private seat.
      const r=await request(c,'/api/v1/rooms/'+c.room+'?afterStateVersion='+c.cursor);
      check(c,r.data);assert.ok(r.data.stateVersion>=c.cursor,'monotone cursor on reconnect');
      resumed.push(r.ms);bytes+=r.bytes;reconnect++;
    });
  }finally{done=true;await monitor;}
  const seconds=(performance.now()-start)/1000,cpu=proc().cpu-cpuStart.cpu;
  assert.ok(initial.length===tier&&resumed.length===tier&&reconnect===tier&&samples>0&&!sampleError&&peakDb>0&&peakDb<=32,'complete HTTP load and bounded DB pool');
  // Resource usage is measured; a monetary invoice is deliberately not fabricated.
  const runnerSeconds=(performance.now()-beginning)/1000;
  console.log(JSON.stringify({work:'S12-W02-T01',status:'PASS',isolated:true,distinctClients:tier,
    requestConcurrency:concurrency,requestCount:tier*2,setupMs:fixed(setupMs),wallMs:fixed(seconds*1000),
    readP95Ms:fixed(p95(initial)),resumeP95Ms:fixed(p95(resumed)),reconnectSuccess:reconnect/tier,
    descriptiveReadP95IntervalMs:descriptiveP95Interval(initial),descriptiveResumeP95IntervalMs:descriptiveP95Interval(resumed),reconnectWilson95:reconnectWilson95(reconnect,tier),
    apiCpuSeconds:fixed(cpu),apiAverageCores:fixed(cpu/seconds),runnerLogicalCpus:os.cpus().length,
    apiPeakRssMiB:fixed(peakRss/1024),dbPoolMax:32,dbObservedPeak:peakDb,dbActivePeak:peakActive,
    dbSamples:samples,responseBytes:bytes,runnerSeconds:fixed(runnerSeconds),
    syntheticRunnerMinuteCostUnits:fixed(runnerSeconds/60),apiCpuSecondsPer1000Requests:fixed(cpu*1000/(tier*2)),
    monetaryCost:null,scope:'single-runner distinct identities, bounded request concurrency, fresh TCP reconnect'}));
}
