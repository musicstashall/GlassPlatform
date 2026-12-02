// Real Chromium layout/bridge smoke; not WebView2 or Windows acceptance.
const {chromium}=require('playwright-core');
const pkg=require('@sparticuz/chromium'),binary=pkg.default||pkg;
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
(async()=>{
 const browser=await chromium.launch({executablePath:await binary.executablePath(),args:binary.args,headless:true});
 try{for(const scale of [1,1.5]){
  const context=await browser.newContext({viewport:{width:1000,height:544},deviceScaleFactor:scale});
  const page=await context.newPage(),errors=[];page.on('pageerror',e=>errors.push(e.message));
  await page.addInitScript(()=>{window.chrome=window.chrome||{};window.chrome.webview={postMessage(){},addEventListener(_,cb){window.receive=cb}};});
  await page.goto('file://'+path.resolve(__dirname,'../res/slideshow.html'));
  await page.evaluate(()=>window.receive({data:{type:'setup-loading',locale:'en'}}));
  const msg=page.locator('#setup-loading-message');assert.equal(await msg.isVisible(),true);
  assert.match(await msg.textContent(),/checking your system and installed components/i);
  const boxes=await page.evaluate(()=>[...document.querySelectorAll('#loading-panel .loading-donut,#setup-loading-message')].map(e=>{const r=e.getBoundingClientRect();return{x:r.x,y:r.y,w:r.width,h:r.height}}));
  assert.ok(boxes[1].y>=boxes[0].y+boxes[0].h);assert.ok(Math.abs(boxes[1].x+boxes[1].w/2-500)<2);
  await page.evaluate(()=>window.receive({data:{type:'setup-loading',locale:'ru'}}));
  assert.match(await msg.textContent(),/проверяем систему и установленные компоненты/i);
  assert.deepEqual(errors,[]);await context.close();
 }console.log('PASS: Chromium Setup loading layout and early RU/EN bridge at 100%/150%');}
 finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
