// Real resource and host messages; no network, download or MSI execution.
const {JSDOM,VirtualConsole}=require('jsdom');
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const html=fs.readFileSync(path.join(__dirname,'../res/slideshow.html'),'utf8');
const icon=html.match(/\.download-retry svg\{([^}]+)\}/)[1];
assert.match(icon,/width:48px;height:48px/);
assert.match(icon,/stroke-width:1.3/);
assert.match(icon,/transition:stroke-width .2s ease/);
assert.match(html,/\.download-retry:hover svg,[^{]+\{stroke-width:2.1\}/);
const buttonStyle=html.match(/\.download-retry\{([^}]+)\}/)[1];
assert.match(buttonStyle,/border:0/);assert.match(buttonStyle,/background:transparent/);assert.match(buttonStyle,/box-shadow:none/);
assert.ok(!html.includes('.download-retry::before'));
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
 assert.ok(retry.querySelector('svg[aria-hidden="true"] path'));
 retry.click();assert.equal(messages.at(-1),message);
 assert.equal(d.getElementById('product-'+id).checked,false,'retry must not select a product');
}
send(rows.map(row=>({...row,catalogRetrying:true})));
assert.equal(d.querySelectorAll('#components-grid .download-retry').length,0);
assert.equal(d.querySelectorAll('#components-grid .card-check-spin').length,2);
send(rows);assert.equal(d.querySelectorAll('#components-grid .download-retry').length,2);
assert.deepEqual(errors,[]);dom.window.close();
console.log('PASS: unified retry icon, accessible catalog/metadata buttons, original IPC, spinner and no implicit selection');
