// Run with jsdom: NODE_PATH=<jsdom installation>/node_modules node this-file
// Exercises the embedded production page and its WebView2 bridge, not DWM/Win32.
const assert=require('node:assert/strict');
const fs=require('node:fs'),path=require('node:path');
const {JSDOM,VirtualConsole}=require('jsdom');
const html=fs.readFileSync(path.join(__dirname,'../res/language-selection.html'),'utf8');
const messages=[],errors=[];let receive;
const consoleOutput=new VirtualConsole();consoleOutput.on('jsdomError',e=>errors.push(e.message));
const dom=new JSDOM(html,{runScripts:'dangerously',virtualConsole:consoleOutput,beforeParse(w){
 w.chrome={webview:{postMessage(message){messages.push(message)},addEventListener(type,handler){assert.equal(type,'message');receive=handler;}}};
}});
const d=dom.window.document,button=d.getElementById('language'),list=d.getElementById('language-options');
assert.equal(d.body.classList.contains('initialized'),false);
receive({data:{type:'language-init',language:'en'}});
assert.equal(d.body.classList.contains('initialized'),true);
assert.equal(d.documentElement.lang,'en');assert.equal(d.getElementById('language-value').textContent,'English');
button.click();assert.equal(button.getAttribute('aria-expanded'),'true');
d.getElementById('option-ru').click();assert.equal(d.documentElement.lang,'ru');
assert.deepEqual(messages.splice(0),['language:ru']);
assert.match(d.getElementById('hint').textContent,/при обслуживании установки, до получения/);
button.dispatchEvent(new dom.window.KeyboardEvent('keydown',{key:'ArrowDown',bubbles:true}));
button.dispatchEvent(new dom.window.KeyboardEvent('keydown',{key:'ArrowDown',bubbles:true}));
button.dispatchEvent(new dom.window.KeyboardEvent('keydown',{key:'Enter',bubbles:true}));
assert.equal(d.documentElement.lang,'en');assert.deepEqual(messages.splice(0),['language:en']);
button.click();assert.equal(list.hidden,false);
receive({data:{type:'language-submit'}});
assert.equal(list.hidden,true);assert.deepEqual(messages.splice(0),['language-confirm:en']);
receive({data:{type:'language-init',language:'invalid'}});assert.equal(d.documentElement.lang,'en');
receive({data:{type:'language-init',language:'ru',preview:true}});
assert.match(d.getElementById('hint').textContent,/В режиме просмотра выбор не сохраняется/);
button.click();d.getElementById('option-en').click();
assert.match(d.getElementById('hint').textContent,/In preview mode, the choice is not saved/);
receive({data:{type:'language-init',language:'en',preview:false}});
assert.doesNotMatch(d.getElementById('hint').textContent,/preview mode/);
assert.deepEqual(errors,[]);dom.window.close();
console.log('PASS: embedded language page, initial value, RU/EN, keyboard and WebView confirmation');
