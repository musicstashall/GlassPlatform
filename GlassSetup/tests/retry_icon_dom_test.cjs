// Real resource and host messages; no network, download or MSI execution.
const {JSDOM,VirtualConsole}=require('jsdom');
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const html=fs.readFileSync(path.join(__dirname,'../res/slideshow.html'),'utf8');
const icon=html.match(/\.download-retry svg\{([^}]+)\}/)[1];
assert.match(icon,/width:30px;height:30px/);
assert.match(icon,/stroke-width:1.65/);
assert.match(icon,/transition:transform .25s ease,opacity .2s ease,stroke-width .2s ease/);
assert.match(html,/\.download-retry:hover svg,[^{]+\{transform:rotate\(35deg\);stroke-width:1.85;opacity:1\}/);
const buttonStyle=html.match(/\.download-retry\{([^}]+)\}/)[1];
assert.match(buttonStyle,/border:0/);assert.match(buttonStyle,/background:transparent/);assert.match(buttonStyle,/box-shadow:none/);
assert.ok(!html.includes('.download-retry::before'));
assert.match(html,/@media\(prefers-reduced-motion:reduce\)\{#components-panel \.download-retry svg\{transition:none;transform:none\}\}/);
assert.match(html,/Нажмите ↻ для повторной проверки/);
let receive;const messages=[],errors=[],vc=new VirtualConsole();vc.on('jsdomError',e=>errors.push(e));
const dom=new JSDOM(html,{url:'https://glassplatform.invalid/?lang=ru',runScripts:'dangerously',virtualConsole:vc,
 beforeParse(w){w.matchMedia=()=>({matches:true,addEventListener(){},removeEventListener(){}});w.CSS={supports:()=>true};
 w.chrome={webview:{addEventListener(t,cb){if(t==='message')receive=cb;},postMessage(m){messages.push(m);}}};}});
const d=dom.window.document;
const base={installed:false,checked:false,locked:false,applySupported:false,recommendationEligible:false,operation:'install',warning:''};
const rows=[{...base,id:'symbols64',title:'Symbols x64',catalogBlocked:true,catalogHint:'Проверка не выполнена',catalogError:'HTTP (503)'},
 {...base,id:'openglass',title:'OpenGlass',metadataBlocked:true,metadataError:'HTTP 403'}];
function send(components){receive({data:{type:'state',appMode:'setup',page:'components',locale:'ru',components,componentsLoading:false}});}
send(rows);
for(const [id,message] of [['symbols64','catalog-retry'],['openglass','metadata-retry:openglass']]){
 const card=d.querySelector('#components-grid [data-product="'+id+'"]');
 const retry=card.querySelector('.download-retry');assert.ok(retry);assert.ok(retry.getAttribute('aria-label'));
 assert.equal(retry.querySelector('svg[aria-hidden="true"] path').getAttribute('d'),'M20 10a8 8 0 1 0-2.2 7.5M20 4v6h-6');
 retry.click();assert.equal(messages.at(-1),message);
 assert.equal(d.getElementById('product-'+id).checked,false,'retry must not select a product');
}
send(rows.map(row=>({...row,catalogRetrying:true})));
assert.equal(d.querySelectorAll('#components-grid .download-retry').length,0);
assert.equal(d.querySelectorAll('#components-grid .card-check-spin').length,2);
send(rows);assert.equal(d.querySelectorAll('#components-grid .download-retry').length,2);
// A successful catalog lookup with no local/remote offer must ALSO expose retry.
const unavailable={...base,id:'symbols32',title:'Symbols x86',packageUnavailable:true};
send([unavailable]);
let missingCard=d.querySelector('#components-grid [data-product="symbols32"]');
assert.ok(missingCard.classList.contains('package-unavailable'));
assert.ok(missingCard.classList.contains('idle'));
assert.equal(missingCard.classList.contains('active'),false);
assert.ok(!html.includes('.c-card.package-unavailable{'),'unavailable must inherit idle colors and opacity, not override them');
assert.equal(missingCard.querySelector('.catalog-check-note').textContent,'Пакет недоступен');
assert.equal(missingCard.querySelector('.comp-decision').disabled,true);
missingCard.querySelector('.download-retry').click();assert.equal(messages.at(-1),'catalog-retry');
assert.equal(d.getElementById('product-symbols32').checked,false);
send([{...unavailable,catalogRetrying:true}]);
assert.ok(d.querySelector('.package-unavailable .card-check-spin'));
assert.equal(d.querySelector('.package-unavailable .download-retry'),null);
// Recovery from the retry clears the unavailable state without auto-selecting.
send([{...unavailable,packageUnavailable:false,applySupported:true,targetVersion:'2.0.0.134',localPackageVersion:'2.0.0.134'}]);
missingCard=d.querySelector('#components-grid [data-product="symbols32"]');
assert.equal(missingCard.classList.contains('package-unavailable'),false);
assert.equal(missingCard.querySelector('.catalog-check-note'),null);
assert.equal(missingCard.querySelector('.download-retry'),null);
assert.equal(d.getElementById('product-symbols32').checked,false);
assert.equal(missingCard.querySelector('.comp-decision').disabled,false);
// Never paint the installed shelf as unavailable or interfere with removal.
send([{...unavailable,installed:true,removeSupported:true,installedPackageVersion:'2.0.0.133'}]);
assert.equal(d.querySelectorAll('#components-installed-grid .package-unavailable').length,0);
assert.equal(d.querySelectorAll('#components-installed-grid .download-retry').length,0);
assert.deepEqual(errors,[]);dom.window.close();
console.log('PASS: unified retry icon, accessible catalog/metadata buttons, original IPC, spinner and no implicit selection');
