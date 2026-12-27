import { DatabaseSync } from "node:sqlite";
import { readFileSync } from "node:fs";
import assert from "node:assert/strict";
import worker from "./worker.mjs";
const db = new DatabaseSync(":memory:");
db.exec(readFileSync(new URL("./schema.sql",import.meta.url),"utf8"));
const env = {LIMITER:{limit:()=>({success:true})}, DB:{prepare(sql){
  const stmt=db.prepare(sql);
  return {bind:(...args)=>({run:()=>stmt.run(...args)}),run:()=>stmt.run()};
}}};
const report={id:"1".repeat(32),schema:1,part:1,rows:[[0,"CPU",0,67,20,55,28,null,3000]]};
async function send(obj,code,{url = "https://test.invalid/v1/report", length, bindings = env} = {}){
  const body=JSON.stringify(obj);
  const response=await worker.fetch(new Request(url,{
    method:"POST",headers:{"Content-Type":"application/json","Content-Length":String(length ?? body.length)},body}),bindings);
  assert.equal(response.status,code);
}
const count=()=>db.prepare("select count(*) n from reports").get().n;
await send(report,204);
await send(report,204);
assert.equal(count(),1);
await send({...report,part:2},204);
await send({...report,email:"private"},400);
await send({...report,rows:[...report.rows,...report.rows]},400);
await send({...report,part:3},400);
await send(report,426,{url:"http://test.invalid/v1/report"});
await send(report,413,{length:1});
await send(report,413,{length:32769});
await send(report,429,{bindings:{...env,LIMITER:{limit:()=>({success:false})}}});
assert.equal(count(),2);
assert.equal((await worker.fetch(new Request("https://test.invalid/v1/report"),env)).status,404);
db.exec("update reports set received=0");
await worker.scheduled(null,env);
assert.equal(count(),0);
console.log("Receiver validation, duplicate suppression, pair, no public reads and expiry passed");
