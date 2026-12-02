// Real Chromium against the read-only preview. Requires playwright-core and
// @sparticuz/chromium; GLASS_PREVIEW_URL points at the mockup server.
const {chromium}=require('playwright-core');
const moduleBinary=require('@sparticuz/chromium');const binary=moduleBinary.default||moduleBinary;
const assert=require('node:assert/strict');
(async()=>{
 const base=process.env.GLASS_PREVIEW_URL;if(!base)throw Error('GLASS_PREVIEW_URL is required');
 const browser=await chromium.launch({executablePath:await binary.executablePath(),args:binary.args,headless:true});
 try{
  for(const scale of [1,1.5]){
   const context=await browser.newContext({viewport:{width:1000,height:540},deviceScaleFactor:scale});
   const page=await context.newPage(),errors=[];page.on('pageerror',e=>errors.push(e.message));
   await page.addInitScript(()=>{
    window.messages=[];
    window.chrome=window.chrome||{};
    window.chrome.webview={postMessage:m=>window.messages.push(m),addEventListener:(_,f)=>{window.receive=f;}};
   });
   await page.goto(base+'/runtime/language-selection.html');
   await page.evaluate(()=>window.receive({data:{type:'language-init',language:'en'}}));
   const combo=page.locator('#language'),list=page.locator('#language-options');
   assert.equal(await page.locator('#heading').textContent(),'Choose a language');
   const hintWidth=await page.locator('#hint').evaluate(e=>e.getBoundingClientRect().width);
   assert.ok(Math.abs(hintWidth-566.67)<2,`hint width: ${hintWidth}`);
   await combo.click();await list.waitFor({state:'visible'});
   const css=await list.evaluate(e=>({background:getComputedStyle(e).backgroundImage,color:getComputedStyle(e).backgroundColor,blur:getComputedStyle(e).backdropFilter,padding:getComputedStyle(e).padding}));
   assert.equal(css.background,'none');assert.match(css.color,/rgba/);assert.match(css.blur,/blur/);assert.equal(css.padding,'0px');
   await page.locator('#option-ru').click();
   assert.equal(await page.locator('#heading').textContent(),'Выберите язык');
   await combo.focus();await page.keyboard.press('ArrowDown');await page.keyboard.press('ArrowDown');await page.keyboard.press('Enter');
   assert.equal(await page.locator('#language-value').textContent(),'English');
   await page.evaluate(()=>window.receive({data:{type:'language-submit'}}));
   assert.deepEqual(await page.evaluate(()=>window.messages),['language:ru','language:en','language-confirm:en']);
   await page.evaluate(()=>window.receive({data:{type:'language-init',language:'ru',preview:true}}));
   assert.match(await page.locator('#hint').textContent(),/В режиме просмотра выбор не сохраняется/);
   await combo.click();await page.locator('#option-en').click();
   assert.match(await page.locator('#hint').textContent(),/In preview mode, the choice is not saved/);
   assert.deepEqual(errors,[]);await context.close();
  }
  console.log('PASS: real Chromium language page, layout, acrylic CSS, mouse/keyboard and bridge at 100%/150%');
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
