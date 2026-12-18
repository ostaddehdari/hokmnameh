// Read-only local evidence input snapshot, shared by offline release and
// device-cohort verification. No cryptographic claim beyond exact bytes,
// ordinary named file identity and conservative repeated observations.
import {createHash} from 'node:crypto';
import {constants,lstatSync,realpathSync,openSync,fstatSync,readSync,closeSync} from 'node:fs';
import {resolve} from 'node:path';

export class EvidenceInputError extends Error {
  constructor(code){super(code);this.code=code;}
}
const need=(v,code)=>{if(!v)throw new EvidenceInputError(code)};
const named=p=>lstatSync(p,{bigint:true});
const same=(a,b)=>a.dev===b.dev&&a.ino===b.ino&&a.size===b.size&&a.nlink===b.nlink&&
  a.mtimeNs===b.mtimeNs&&a.ctimeNs===b.ctimeNs;
function direct(path){need(realpathSync(path)===path,'alias')}
function observe(path,maxBytes,keepBytes){
  let fd;
  try{
    direct(path);
    const before=named(path);
    need(before.isFile()&&before.nlink===1n,'type');
    need(before.size>0n&&before.size<=BigInt(maxBytes),'size');
    fd=openSync(path,constants.O_RDONLY|(constants.O_NONBLOCK??0)|(constants.O_NOFOLLOW??0));
    const opened=fstatSync(fd,{bigint:true});
    need(opened.isFile()&&same(before,opened),'changed');
    const size=Number(opened.size),chunk=Buffer.alloc(Math.min(size,1024*1024)),hash=createHash('sha256');
    const bytes=keepBytes?Buffer.alloc(size):null;
    let used=0;
    while(used<size){
      const n=readSync(fd,chunk,0,Math.min(chunk.length,size-used),null);
      need(n>0,'changed');
      const part=chunk.subarray(0,n);hash.update(part);
      if(bytes)part.copy(bytes,used);used+=n;
    }
    const extra=Buffer.alloc(1);
    need(readSync(fd,extra,0,1,null)===0,'changed');
    const after=fstatSync(fd,{bigint:true}),last=named(path);
    direct(path);
    need(after.isFile()&&last.isFile()&&same(opened,after)&&same(opened,last),'changed');
    return {snapshot:opened,sha256:hash.digest('hex'),bytes};
  }catch(e){
    if(e instanceof EvidenceInputError)throw e;
    throw new EvidenceInputError('unreadable');
  }finally{if(fd!==undefined)closeSync(fd);}
}

export class EvidenceInputSet {
  #entries=new Map();
  #identities=new Set();
  capture(rawPath,maxBytes,keepBytes=false){
    need(typeof rawPath==='string'&&rawPath.length>0&&Number.isSafeInteger(maxBytes)&&maxBytes>0,'unreadable');
    const path=resolve(rawPath);
    need(!this.#entries.has(path),'alias');
    const read=observe(path,maxBytes,keepBytes),id=read.snapshot.dev+':'+read.snapshot.ino;
    need(!this.#identities.has(id),'alias');
    this.#identities.add(id);
    this.#entries.set(path,{snapshot:read.snapshot,sha256:read.sha256,maxBytes});
    return {bytes:read.bytes,sha256:read.sha256};
  }
  recheck(){
    // Rehash every named input, including large APK/AAB files, before
    // accepting the decision. Finally recheck every named identity again
    // so an earlier input cannot silently change during a later re-read.
    // This is a conservative consistency check, not an atomic snapshot.
    try{
      for(const [path,prior] of this.#entries){
        const read=observe(path,prior.maxBytes,false);
        need(same(prior.snapshot,read.snapshot)&&prior.sha256===read.sha256,'changed');
      }
      for(const [path,prior] of this.#entries){
        direct(path);
        const current=named(path);
        need(current.isFile()&&same(prior.snapshot,current),'changed');
      }
    }catch{throw new EvidenceInputError('changed')}
  }
}
