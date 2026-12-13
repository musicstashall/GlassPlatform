// Actual production DOM, no network or Windows operations.
const {JSDOM,VirtualConsole}=require('jsdom');
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const errors=[],messages=[];let receive;
const vc=new VirtualConsole();vc.on('jsdomError',e=>errors.push(e));
const dom=new JSDOM(fs.readFileSync(path.join(__dirname,'../res/slideshow.html'),'utf8'),{
 url:'https://glassplatform.invalid/?lang=ru',runScripts:'dangerously',virtualConsole:vc,
 beforeParse(w){w.matchMedia=()=>({matches:true,addEventListener(){},removeEventListener(){}});w.CSS={supports:()=>true};w.chrome={webview:{addEventListener(t,fn){receive=fn;},postMessage(m){messages.push(m);}}};}
});
const d=dom.window.document,send=data=>receive({data:{type:'state',...data}});
for(const locale of ['ru','en']){
 const components=['x64','x86','settings64','settings32','openglass','secureUxTheme','openglassResources'].map(id=>({id,title:id,checked:true,installed:true,operation:'update',installedVersion:'1.0',targetVersion:'2.0',remoteVersion:'2.0',applySupported:true}));
 send({locale,page:'components',components:components.map((c,i)=>({...c,downloadRequired:i!==0})),downloads:[]});
 assert.equal(d.querySelectorAll('.product-transfer').length,0,'selection does not create progress before Next');
 assert.ok(d.querySelector('#product-x64').closest('.c-card').classList.contains('download-local'));
 assert.ok(d.querySelector('#product-settings64').closest('.c-card').classList.contains('download-planned'));
 send({locale,page:'components',components,downloads:components.map(c=>({id:c.id,phase:'preparing',total:0,bytes:0}))});
 assert.equal(d.querySelector('.c-slot-right').classList.contains('is-hidden'),false,'a hidden plan opens when preparation starts');
 assert.equal(d.querySelector('.c-slot-left').classList.contains('is-hidden'),true,'Available closes to make room for the plan');
 assert.equal(d.querySelectorAll('#components-installed-grid .product-transfer').length,7);
 assert.equal(d.querySelector('#components-downloads'),null,'aggregate progress uses the existing native footer strip');
 const jobs=components.map((c,i)=>({id:c.id,phase:'downloading',total:(i+1)*1024,bytes:(i+1)*512,elapsedMs:2000,network:true}));
 const cancel=d.querySelector('#components-plan-items .plan-cancel');cancel.focus();
 send({downloads:jobs});
 assert.equal(d.activeElement,cancel,'progress must not replace focused plan controls');
 assert.match(d.querySelector('#components-plan-items .plan-transfer-status').textContent,/50%/);
 assert.equal(d.querySelector('#components-installed-grid .product-transfer i').style.width,'50%');
 assert.equal(d.querySelector('.product-transfer').style.getPropertyValue('--transfer-progress'),'50%');
 assert.ok(d.querySelector('.product-transfer').classList.contains('is-transferring'));
 const css=d.querySelector('style').textContent;
 assert.match(css,/\.product-transfer\{[^}]*width:var\(--transfer-progress,0%\)/);
 assert.match(css,/\.c-card\.dragging \.product-transfer,\.c-card\.drag-ghost \.product-transfer\{transition:none\}/);
 assert.match(css,/@keyframes product-transfer-shine\{0%\{transform:translateX\(-100%\)\}50%,100%\{transform:translateX\(100%\)\}\}/);
 assert.match(css,/animation:product-transfer-shine 3\.2s linear infinite/);
 assert.match(css,/prefers-reduced-motion:reduce/);
 assert.match(css,/#components-panel \.c-card\.download-progress:hover\{border-color:#83d9a685;background:linear-gradient\(130deg,#262942,#1b1e31\)\}/);
 assert.match(css,/#components-panel \.c-card-top,#components-panel \.c-meta,#components-panel \.c-foot\{pointer-events:none\}/);
 assert.match(css,/#components-panel \.c-card-top \.comp-name\{flex:0 1 auto;width:max-content;max-width:100%;min-width:0\}/);
 // A drag ghost is presentation-only, but its progress must track its source on every host tick.
 const dragCard=d.querySelector('#components-installed-grid [data-product="settings64"]'),dragTarget=dragCard.querySelector('.c-meta');
 d.elementFromPoint=()=>d.querySelector('[data-component-drop="installed"]');
 const pointer=(type,target,x,y)=>{const event=new dom.window.MouseEvent(type,{bubbles:true,cancelable:true,button:0,clientX:x,clientY:y});Object.defineProperties(event,{pointerType:{value:'mouse'},pointerId:{value:42}});target.dispatchEvent(event);};
 pointer('pointerdown',dragTarget,100,100);pointer('pointermove',d,110,110);
 const ghost=d.querySelector('#components-panel .c-card.drag-ghost');assert.ok(ghost,'pointer movement creates the drag ghost');
 const sourceBar=dragCard.querySelector('.product-transfer'),ghostBar=ghost.querySelector('.product-transfer');
 assert.equal(ghostBar.style.getPropertyValue('--transfer-progress'),sourceBar.style.getPropertyValue('--transfer-progress'));
 const advanced=jobs.map(j=>({...j,bytes:Math.floor(j.total*.75)}));send({downloads:advanced});
 assert.ok(ghost.classList.contains('download-progress'));
 assert.equal(ghost.classList.contains('download-local'),false,'an in-flight download must not look fully downloaded');
 assert.equal(ghost.querySelector('.product-transfer').style.getPropertyValue('--transfer-progress'),'75%');
 assert.equal(ghost.querySelector('.product-transfer').style.getPropertyValue('--transfer-progress'),dragCard.querySelector('.product-transfer').style.getPropertyValue('--transfer-progress'));
 assert.equal(ghost.querySelector('.product-transfer').getAttribute('aria-valuenow'),dragCard.querySelector('.product-transfer').getAttribute('aria-valuenow'));
 const ready=jobs.map(j=>({...j,phase:'ready',bytes:j.total}));send({downloads:ready});
 assert.ok(ghost.classList.contains('download-local'));
 assert.equal(ghost.classList.contains('download-progress'),false);
 assert.equal(ghost.querySelector('.product-transfer').style.opacity,dragCard.querySelector('.product-transfer').style.opacity);
 const dragFailure=jobs.map(j=>({...j,phase:'error',error:'HTTP 404'}));send({downloads:dragFailure});
 assert.ok(ghost.classList.contains('download-failed'));
 assert.equal(ghost.querySelector('.download-retry')?.dataset.tooltip,dragCard.querySelector('.download-retry')?.dataset.tooltip);
 d.dispatchEvent(new dom.window.Event('pointercancel',{bubbles:true,cancelable:true}));
 assert.equal(d.querySelector('#components-panel .c-card.drag-ghost'),null,'pointer cancel cleans up the mirrored ghost');
 // Removing the plan row cancels the same native selection IPC and hides stale progress immediately.
 cancel.click();assert.equal(messages.at(-1),'component:settings64:0');
 assert.equal(d.querySelector('#product-settings64').checked,false);
 assert.equal(d.querySelector('#components-plan-items li[data-product="settings64"]'),null);
 const failed=jobs.map(j=>({...j,phase:'error',error:'HTTP 404'}));send({downloads:failed});
 const retry=d.querySelector('#components-installed-grid .download-retry');assert.ok(retry);assert.equal(retry.textContent,'');assert.equal(retry.getAttribute('aria-label'),locale==='ru'?'Повторить загрузку':'Retry download');assert.ok(retry.parentElement.classList.contains('c-card'));assert.match(retry.dataset.tooltip,/HTTP 404/);assert.match(css,/download-retry\{position:absolute;left:50%;top:50%/);assert.match(css,/\.download-retry svg\{display:block;width:30px;height:30px/);assert.match(css,/download-retry:hover svg/);assert.equal(d.querySelectorAll('.product-transfer.is-transferring').length,0);retry.click();assert.match(messages.at(-1),/^download-retry:/);
 send({downloads:jobs.map(j=>({...j,phase:'verifying',bytes:j.total}))});
 assert.equal(d.querySelectorAll('.download-retry').length,0);
 assert.equal(d.querySelectorAll('.product-transfer.is-transferring').length,0);
 assert.match(d.querySelector('#components-plan-items .plan-transfer-status').textContent,locale==='ru'?/Проверка/:/Verifying/);
 assert.ok(!d.querySelector('#components-plan-items .plan-transfer-status').textContent.includes('100%'));
 send({downloads:jobs.map(j=>({...j,phase:'ready',bytes:j.total}))});
 assert.equal(d.querySelectorAll('#components-installed-grid .product-transfer[aria-valuenow="100"]').length,6);
 assert.equal(d.querySelectorAll('#components-installed-grid .download-local').length,6);
 send({downloads:[]});assert.equal(d.querySelector('#components-downloads'),null);
 assert.equal(d.querySelectorAll('#components-installed-grid .product-transfer').length,0);
}
d.querySelector('[data-component-pin="available"]').click();
d.querySelector('[data-component-pin="plan"]').click();
assert.equal(d.querySelector('.c-slot-left').classList.contains('is-hidden'),false);
assert.equal(d.querySelector('.c-slot-right').classList.contains('is-hidden'),false);
send({page:'components',downloads:[{id:'x64',phase:'downloading',total:100,bytes:40}]});
assert.equal(d.querySelector('.c-slot-left').classList.contains('is-hidden'),false,'an already open plan is left alone');
assert.equal(d.querySelector('.c-slot-right').classList.contains('is-hidden'),false);
assert.equal(errors.length,0,errors.map(String).join('\n'));dom.window.close();
console.log('PASS: production RU/EN seven product transfers, per-product progress, no extra aggregate strip, stable focus, cancel IPC, error retry, verification and ready states');
