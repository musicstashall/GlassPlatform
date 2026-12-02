// Document transition in one Chromium page; does not simulate Win32/WebView2.
const {chromium}=require('playwright-core');
const pkg=require('@sparticuz/chromium'),binary=pkg.default||pkg;
const path=require('node:path'),assert=require('node:assert/strict');
(async()=>{
 const browser=await chromium.launch({executablePath:await binary.executablePath(),args:binary.args,headless:true});
 try{for(const scale of [1,1.5]){
  const context=await browser.newContext({viewport:{width:1000,height:600},deviceScaleFactor:scale});
  const page=await context.newPage(),errors=[];
  page.on('pageerror',e=>errors.push(e.message));
  await page.addInitScript(()=>{window.bridgeMessages=[];window.chrome=window.chrome||{};window.chrome.webview={postMessage(m){window.bridgeMessages.push(m)},addEventListener(_,f){window.receive=f}}});
  await page.goto('file://'+path.resolve(__dirname,'../res/language-selection.html'));
  await page.evaluate(()=>window.receive({data:{type:'language-init',language:'en'}}));
  await page.click('#language');await page.click('#option-ru');
  assert.equal(await page.locator('#language-next').isVisible(),true);assert.equal(await page.locator('#language-cancel').isVisible(),true);
  const footer=await page.locator('.footer').boundingBox();assert.equal(footer.y,544);assert.equal(footer.height,56);
  await page.click('#language-next');assert.equal(await page.locator('#language-next').isDisabled(),true);
  await page.evaluate(()=>window.receive({data:{type:'language-submit'}}));
  assert.deepEqual(await page.evaluate(()=>window.bridgeMessages),['language:ru','language-next','language-confirm:ru']);
  // Navigate the same browser page, as the retained WebView controller does.
  await page.goto('file://'+path.resolve(__dirname,'../res/slideshow.html')+'?lang=ru-RU');
  await page.evaluate(()=>window.receive({data:{type:'setup-loading',locale:'ru'}}));
  assert.match(await page.locator('#setup-loading-message').textContent(),/проверяем систему и установленные компоненты/i);
  await page.evaluate(()=>window.receive({data:{type:'init',appMode:'setup',locale:'ru',page:'checking'}}));
  assert.equal(await page.locator('#stage').getAttribute('data-mode'),'checking');
  assert.deepEqual(errors,[]);await context.close();
 }
 console.log('PASS: WebView language footer and transition in Chromium at 100% and 150%');
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1});
