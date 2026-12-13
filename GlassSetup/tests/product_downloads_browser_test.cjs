// Chromium geometry for production package progress; no Setup/network execution.
const {chromium}=require('playwright-core'),pkg=require('@sparticuz/chromium');
const binary=pkg.default||pkg,path=require('node:path'),assert=require('node:assert/strict');
(async()=>{
 const browser=await chromium.launch({executablePath:await binary.executablePath(),args:binary.args,headless:true});
 try{
  const page=await browser.newPage({viewport:{width:1000,height:540},reducedMotion:'reduce'});
  await page.route('https://glassplatform.invalid/**',r=>r.abort());
  await page.addInitScript(()=>{window.posts=[];window.chrome={webview:{postMessage(message){window.posts.push(message);},addEventListener(t,f){window.receive=f;}}};});
  await page.goto('file://'+path.resolve(__dirname,'../res/slideshow.html'));
  for(const locale of ['ru','en']){
   await page.evaluate(locale=>window.receive({data:{type:'state',page:'components',locale,components:['x64','x86','settings64','settings32','openglass','secureUxTheme'].map(id=>({id,title:id,checked:true,installed:true,installedVersion:'2.0.0.105',targetVersion:'2.0.0.106',operation:'update'})),downloads:['x64','x86','settings64','settings32','openglass','secureUxTheme'].map(id=>({id,phase:'downloading',network:true,total:10485760,bytes:5242880,elapsedMs:2000}))}}),locale);
   await page.waitForTimeout(400);
   const geometry=await page.evaluate(()=>{
    const lane=document.querySelector('.c-lane.installed').getBoundingClientRect();
    return {extraStrip:!!document.getElementById('components-downloads'),laneBottom:lane.bottom,bars:document.querySelectorAll('#components-installed-grid .product-transfer').length,
     rows:[...document.querySelectorAll('#components-installed-grid .c-card')].map(card=>{const bar=card.querySelector('.product-transfer').getBoundingClientRect(),rect=card.getBoundingClientRect(),fill=card.querySelector('.product-transfer i').getBoundingClientRect();return bar.left>=rect.left&&bar.right<=rect.right&&bar.top>=rect.top&&bar.bottom<=rect.bottom&&bar.height>rect.height*.9&&Math.abs(bar.width/rect.width-.5)<.03&&Math.abs(fill.width/bar.width-.5)<.03&&card.querySelector('.product-transfer').style.getPropertyValue('--transfer-progress')==='50%';})};
   });
   assert.equal(geometry.extraStrip,false);assert.ok(geometry.laneBottom<=540,JSON.stringify(geometry));assert.equal(geometry.bars,6);assert.ok(geometry.rows.every(Boolean));
   const surfaces=await page.evaluate(()=>{
    const card=document.querySelector('#components-installed-grid .c-card'),bar=card.querySelector('.product-transfer');
    const fill=getComputedStyle(bar).backgroundImage;
    const original=card.className;card.className='c-card is-activated';const updated=getComputedStyle(card).backgroundImage;card.className=original;
    return {fill,updated,progress:bar.style.getPropertyValue('--transfer-progress'),reduced:getComputedStyle(bar,'::after').display};
   });
   assert.equal(surfaces.fill,surfaces.updated,'download and activated card use identical opaque green surface');
   assert.equal(surfaces.progress,'50%');assert.equal(surfaces.reduced,'none');
   const dragCard=page.locator('#components-installed-grid [data-product="x64"]'),dragBox=await dragCard.boundingBox();
   assert.ok(dragBox,'the selected product card is visible for a real pointer drag');
   const start={x:dragBox.x+dragBox.width*.55,y:dragBox.y+dragBox.height*.5};
   await page.mouse.move(start.x,start.y);await page.mouse.down();await page.mouse.move(start.x+24,start.y+18,{steps:4});
   await page.locator('#components-panel .c-card.drag-ghost').waitFor();
   const updateDownloads=async(phase,percent)=>page.evaluate(({phase,percent})=>{
    const ids=['x64','x86','settings64','settings32','openglass','secureUxTheme'],total=10485760;
    window.receive({data:{type:'state',downloads:ids.map(id=>({id,phase,network:true,total,bytes:Math.floor(total*percent/100),elapsedMs:2000,error:phase==='error'?'HTTP 404':''}))}});
   },{phase,percent});
   for(const percent of [25,75]){
    await updateDownloads('downloading',percent);
    const mirror=await page.evaluate(()=>{
     const source=document.querySelector('#components-installed-grid [data-product="x64"]'),ghost=document.querySelector('#components-panel .c-card.drag-ghost');
     const bar=card=>card?.querySelector('.product-transfer');
     return {source:bar(source)?.style.getPropertyValue('--transfer-progress'),ghost:bar(ghost)?.style.getPropertyValue('--transfer-progress'),inProgress:ghost?.classList.contains('download-progress'),local:ghost?.classList.contains('download-local')};
    });
    assert.equal(mirror.source,percent+'%');assert.equal(mirror.ghost,mirror.source,'drag ghost progress follows the source on every host update');
    assert.equal(mirror.inProgress,true);assert.equal(mirror.local,false,'in-flight ghost must not show the full downloaded surface');
   }
   await updateDownloads('ready',100);
   const completed=await page.evaluate(()=>{
    const source=document.querySelector('#components-installed-grid [data-product="x64"]'),ghost=document.querySelector('#components-panel .c-card.drag-ghost');
    return {sourceLocal:source.classList.contains('download-local'),ghostLocal:ghost.classList.contains('download-local'),sourceOpacity:source.querySelector('.product-transfer').style.opacity,ghostOpacity:ghost.querySelector('.product-transfer').style.opacity};
   });
   assert.equal(completed.ghostLocal,completed.sourceLocal);assert.equal(completed.ghostOpacity,completed.sourceOpacity);
   await updateDownloads('error',75);
   const retryMirrors=await page.evaluate(()=>{
    const source=document.querySelector('#components-installed-grid [data-product="x64"]'),ghost=document.querySelector('#components-panel .c-card.drag-ghost');
    return {source:source.querySelector('.download-retry')?.dataset.tooltip,ghost:ghost.querySelector('.download-retry')?.dataset.tooltip,failed:ghost.classList.contains('download-failed')};
   });
   assert.equal(retryMirrors.ghost,retryMirrors.source);assert.equal(retryMirrors.failed,true);
   await page.mouse.up();await page.locator('#components-panel .c-card.drag-ghost').waitFor({state:'detached'});
   await page.evaluate(()=>window.receive({data:{type:'state',downloads:[]}}));
   assert.equal(await page.locator('#components-panel').evaluate(el=>el.classList.contains('has-downloads')),false);
  }
  console.log('PASS: Chromium RU/EN progress widths, live drag-ghost sync at 25/75%, ready/error visuals, and native footer progress');
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exit(1);});
