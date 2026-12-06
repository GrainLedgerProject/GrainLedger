const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const {chromium}=require(process.env.GRAINLEDGER_PLAYWRIGHT_MODULE||'playwright');
async function open(){
 const f=JSON.parse(fs.readFileSync(process.env.GRAINLEDGER_TEST_FIXTURE));assert.equal(f.isolatedTestData,true);for(const u of [f.api,f.ui])assert.equal(new URL(u).hostname,'127.0.0.1');
 const out=path.resolve(process.env.GRAINLEDGER_TEST_OUTPUT||path.join(__dirname,'output'));fs.mkdirSync(out,{recursive:true});
 const b=await chromium.launch({headless:true,executablePath:process.env.GRAINLEDGER_CHROMIUM_EXECUTABLE});const p=await b.newPage({viewport:{width:1600,height:1100}});p.setDefaultTimeout(60000);
 const save=(n,x)=>fs.writeFileSync(path.join(out,n+'.json'),JSON.stringify(x,null,2));
 const api=async(method,url,body)=>p.evaluate(async({method,url,body})=>{let headers={};if(method!=='GET'){const c=await(await fetch('/api/auth/csrf')).json();headers={'Content-Type':'application/json','X-CSRF-TOKEN':c.token};}const r=await fetch(url,{method,headers,body:body===undefined?undefined:JSON.stringify(body)});const text=await r.text();let data;try{data=JSON.parse(text)}catch{data=text}return{status:r.status,data};},{method,url,body});
 const login=async role=>{await p.goto(f.api+'/__browser/session/'+role,{waitUntil:'domcontentloaded'});for(let attempt=0;attempt<3;attempt++){await p.goto(f.ui+'/sign-in?google=complete',{waitUntil:'domcontentloaded'});try{await p.waitForURL(u=>!u.pathname.includes('sign-in'),{waitUntil:'domcontentloaded',timeout:20000});return;}catch(error){if(attempt===2)throw error;await p.reload({waitUntil:'domcontentloaded'});}}};
 const snap=async n=>{fs.writeFileSync(path.join(out,n+'.txt'),await p.locator('body').innerText());save(n+'-controls',await p.locator('input,select,button,textarea').evaluateAll(es=>es.map(e=>({tag:e.tagName,id:e.id,text:e.innerText,value:e.value,type:e.type,disabled:e.disabled,options:e.tagName==='SELECT'?[...e.options].map(o=>({value:o.value,text:o.text})):undefined}))));await p.screenshot({path:path.join(out,n+'.png'),fullPage:true});};
 return{f,out,b,p,api,login,snap,save};
}
module.exports={open};

