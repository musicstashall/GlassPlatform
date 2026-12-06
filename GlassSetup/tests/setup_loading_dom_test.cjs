// Production loading panel and early Setup-only locale bridge (jsdom, not Win32).
const {JSDOM,VirtualConsole}=require('jsdom');
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const html=fs.readFileSync(path.join(__dirname,'../res/slideshow.html'),'utf8');
function open(host){
 let receive;const errors=[],messages=[];const vc=new VirtualConsole();vc.on('jsdomError',e=>errors.push(e.message));
 const dom=new JSDOM(html,{runScripts:'dangerously',url:'https://glassplatform.invalid/',virtualConsole:vc,beforeParse(w){
  w.GLASSPLATFORM_HOST=host;w.matchMedia=()=>({matches:true,addEventListener(){},removeEventListener(){}});w.CSS={supports:()=>true};
  w.chrome={webview:{addEventListener(_event,cb){receive=cb},postMessage(m){messages.push(m)}}};
 }});
 return {dom,receive,errors,messages};
}
const setup=open('setup'),doc=setup.dom.window.document,msg=doc.getElementById('setup-loading-message');
assert.equal(msg.hidden,true);assert.ok(setup.messages.includes('ready'));
setup.receive({data:{type:'setup-loading',locale:'en'}});
assert.equal(doc.documentElement.lang,'en');assert.equal(msg.hidden,false);assert.match(msg.textContent,/checking your system and installed components/i);
setup.receive({data:{type:'setup-loading',locale:'ru'}});
assert.equal(doc.documentElement.lang,'ru');assert.match(msg.textContent,/проверяем систему и установленные компоненты/i);
setup.receive({data:{type:'init',appMode:'setup',locale:'en',page:'checking'}});
assert.equal(doc.documentElement.lang,'en');assert.deepEqual(setup.errors,[]);setup.dom.window.close();
const unins=open('unins');unins.receive({data:{type:'init',appMode:'unins',locale:'en'}});
assert.equal(unins.dom.window.document.getElementById('setup-loading-message').hidden,true);
assert.deepEqual(unins.errors,[]);unins.dom.window.close();
console.log('PASS: Setup early loading locale/status before init, later init, Unins unchanged');
