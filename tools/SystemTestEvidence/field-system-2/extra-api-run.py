import requests,uuid,json,os
base='http://127.0.0.1:25440/api'; out=[]
def login(email): return requests.post(base+'/auth/login',json={'email':email,'password':'Synthetic!Pass1234'}).json()['accessToken']
def call(label,method,path,token,body=None):
 r=requests.request(method,base+path,headers={'Authorization':'Bearer '+token},json=body); b=r.json() if 'application/json' in r.headers.get('content-type','') else r.text; print(label,r.status_code,str(b)[:150]); out.append({'label':label,'method':method,'path':path,'body':body,'status':r.status_code,'response':b});return r
a=login('admin@grainledger.local'); p=login('purchasing@grainledger.local'); fac='668ecb0e-a422-4826-92c4-da0005365b84'
for resource in ('locations','equipment'):
 id=str(uuid.uuid4()); body={'id':id,'facilityId':fac,'name':'Synthetic Field2 '+resource};
 if resource=='locations':body['kind']='STORE'
 r=call('ST02 create '+resource,'POST','/ledger/'+resource,a,body); v=r.json().get('version'); call('ST02 update '+resource,'PUT','/ledger/'+resource+'/'+id,a,{'name':'Field2 changed '+resource,'version':v});call('ST02 stale '+resource,'PUT','/ledger/'+resource+'/'+id,a,{'name':'Stale','version':v})
call('ST02 read setup','GET','/ledger/setup',a)
body={'deviceId':'field2-invalid','clientOperationId':str(uuid.uuid4()),'capturedAt':'2026-12-05T16:00:00Z','payloadSchemaVersion':2,'payload':{'entityId':str(uuid.uuid4()),'farmerId':'0a6793f9-75cd-4df2-8b8d-83a735fa1588','geometry':{'type':'Point','coordinates':[106.35,100.0]},'areaHa':1.25}};call('ST04 invalid geometry','POST','/plots',p,body);call('ST04 original valid plot','GET','/plots/4515b6ec-9cc0-45f1-bdd0-03c0c42f49ee',p)
open(os.environ['E']+'/extra-api-results.json','w').write(json.dumps(out,indent=2))
