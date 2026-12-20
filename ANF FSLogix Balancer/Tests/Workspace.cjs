// Run with playwright-core installed and CHROMIUM_PATH pointing to a local Chromium.
const { chromium } = require('playwright-core');
const { pathToFileURL } = require('node:url');
const path = require('node:path');
const assert = require('node:assert/strict');

(async () => {
  const browser = await chromium.launch({executablePath: process.env.CHROMIUM_PATH});
  try {
    const page = await browser.newPage({viewport:{width:1170,height:840}});
    const errors = [];
    page.on('pageerror', e=>errors.push(e.message));
    await page.addInitScript(() => {
      const paths = ['new','old'].map(name=>'\\\\lab.example\\'+name);
      const state = {
        host:'TEST',fields:[
          {key:'TotalProfiles',label:'Total profiles',group:'2. Policy',type:'Int32',value:1000},
          {key:'BatchSnapshots',label:'Batch snapshots',group:'4. Balance',type:'Boolean',value:false}
        ],sources:[paths[1]],paths,known:paths,Status:'Plan awaiting acceptance',
        Version:'A1234567',Mode:'Discovery only',Placement:1,Schedule:0,Days:[],TimeZone:'UTC',
        LocalStart:'01:00',LocalEnd:'03:00',Preset:1,BatchSize:4,Capacity:1,Throughput:1,
        AfterSwitch:1,KeepOriginalDays:7,Computers:['TEST\\HOST$'],
        Order:'Proposed order\n'+paths.join('\n'),
        Inventory:paths.map((p,i)=>p+' | Capacity 10% | '+i+' profiles | 1/10 GiB | 1 days').join('\n')
      };
      let handler;window.fixture=state;
      window.events=[];
      window.chrome=window.chrome||{};
      window.chrome.webview={
        addEventListener:(name,fn)=>window.emit=handler=fn,
        postMessage:msg=>{
          events.push(msg);
          if(msg.action==='rendered')return;
          if(msg.action==='settingsSave'){handler({data:{review:{title:'Save draft',impact:'Updated settings'}}});return}
          if(msg.approval===false){handler({data:{error:'Request canceled.'}});return}
          if(msg.action==='monitorDeploy'||msg.action==='monitorVerify'){
            const verified=msg.action==='monitorVerify';
            handler({data:{...state,action:msg.action,result:{workspace:'existing',marker:'sample',deployed:!verified,verified,detail:verified?'Event matched':'Azure query failed'}}});return
          }
          if('approval' in msg){handler({data:{...state,action:'settingsSave',result:'Saved'}});return}
          if(msg.action==='shares'){handler({data:{...state,action:msg.action,result:[]}});return}
          if(msg.action==='certificates'){handler({data:{...state,action:msg.action,result:{dns:'lab.example',items:[]}}});return}
          if(msg.action==='monitorFind'){handler({data:{...state,action:msg.action,result:{vm:{NewWorkspace:'test-log',Region:'test'},workspaces:['existing | test'],agent:true,groups:[]}}});return}
          handler({data:{...state,action:msg.action,result:{
            identity:{Passed:['TEST'],Machine:'TEST',Missing:window.denied?['account']:[]},
            readiness:['Managed identity  ARM token acquired'],Detail:'1 remaining'
          }}});
        }
      };
    });
    await page.goto(pathToFileURL(path.resolve(__dirname,'../Controller/Workspace.html')).href);
    const click=action=>page.click('[data-action="'+action+'"]');
    assert.equal(await page.textContent('h1'),'Move profiles off old');
    assert.deepEqual(await page.evaluate(()=>checkScreens()),[4,11,true]);
    await click('checks');
    assert.equal(await page.locator('[data-action="repair"]').count(),0);
    await page.evaluate(()=>window.denied=true);
    await click('checks');
    assert.equal(await page.locator('[data-action="repair"]').count(),1);
    await page.evaluate(()=>window.denied=false);
    await click('repair');
    assert.equal(await page.locator('[data-action="repair"]').count(),0);
    await click('go1');
    await click('preview');
    assert.deepEqual(await page.evaluate(()=>events.at(-1).selected),['\\\\lab.example\\old']);
    await click('go3');
    await page.selectOption('#schedule','1');
    for(const name of ['copies','automatic','protected','writes']) await page.check('#'+name);
    await click('rules');
    const request=await page.evaluate(()=>events.at(-1));
    assert.equal(request.action,'rules');
    assert.equal(request.schedule,1);
    assert.ok(request.protected && request.copies && request.writes && request.automatic);
    for(const viewport of [{width:1170,height:840},{width:820,height:600}]){
      await page.setViewportSize(viewport);
      for(let i=0;i<11;i++){
        await click('go'+i);
        assert.ok(await page.evaluate(()=>document.body.scrollWidth<=innerWidth),'overflow on page '+i);
      }
    }
    assert.ok(!(await page.evaluate(()=>events.some(x=>['accept','end','pause'].includes(x.action)))));
    await click('go8');
    await page.fill('[data-key="TotalProfiles"]','800');
    await click('cat4');
    await page.check('[data-key="BatchSnapshots"]');
    await click('settingsSave');
    assert.deepEqual(await page.evaluate(()=>events.at(-1).changes),{TotalProfiles:800,BatchSnapshots:true});
    await page.keyboard.press('Escape');
    await page.waitForFunction(()=>events.at(-1).approval===false,null,{timeout:1500});
    assert.equal(await page.isChecked('[data-key="BatchSnapshots"]'),true);
    await click('settingsSave');
    await page.click('dialog .main');
    await page.waitForFunction(()=>events.at(-1).approval===true,null,{timeout:1500});
    assert.equal(await page.evaluate(()=>events.at(-1).approval),true);
    await click('go9');
    await click('monitorTest');
    assert.equal(await page.evaluate(()=>events.at(-1).workspace),'existing | test');
    await click('monitorDeploy');
    assert.match(await page.textContent('#notice'),/confirmed deployment.*query failed/);
    assert.equal(await page.locator('[data-action="monitorWorkbook"]').count(),1);
    await click('monitorVerify');
    assert.match(await page.textContent('#page'),/Delivery verified/);
    await click('go7');
    await click('endpoint');
    assert.equal(await page.evaluate(()=>events.at(-1).thumb),'');
    await page.evaluate(()=>emit({data:{first:true,host:'TEST',result:{domain:'lab.example',identity:{Missing:['resource group']}}}}));
    assert.equal(await page.locator('[data-action="install"]').count(),0);
    assert.equal(await page.locator('[data-action="firstRepair"]').count(),1);
    await page.evaluate(()=>emit({data:{first:true,host:'TEST',result:{domain:'lab.example',identity:{Missing:[]}}}}));
    await page.fill('#account','LAB\\svc');
    await click('install');
    assert.deepEqual(await page.evaluate(()=>events.find(m=>m.action==='install')),{action:'install',account:'LAB\\svc'});
    await page.evaluate(()=>emit({data:{...fixture,locked:true,sources:[],action:'catalog',result:{Pools:['/P1'],Hosts:['/H1'],Checks:[]}}}));
    await page.check('.pool');await page.check('.hostpool');await click('shares');
    assert.deepEqual(await page.evaluate(()=>events.at(-1).pools),['/P1']);
    assert.deepEqual(errors,[]);
    console.log('Workflow navigation, access resolution, preview, rules, settings, cancellation, delivery, monitoring and setup passed.');
  } finally {await browser.close();}
})();
