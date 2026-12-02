// Portable DOM contracts: mock language combobox + actual WebView copy menu.
// Requires jsdom; this does not exercise Win32/DWM or visually render acrylic.
const {JSDOM,VirtualConsole}=require('jsdom');
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const root=path.join(__dirname,'..');
const fixture=fs.readFileSync(path.join(root,'docs/mockups/language-selection.html'),'utf8');
const popupCss=fixture.match(/\.combo-list\s*\{([^}]*)\}/)[1];
assert.match(popupCss,/padding:\s*0/);assert.match(popupCss,/background:\s*rgba\(/);
assert.match(popupCss,/backdrop-filter:\s*blur\(/);assert.doesNotMatch(popupCss,/gradient\(/);
assert.match(fixture,/при обслуживании установки, до получения/);
const preview=new JSDOM(fixture,{runScripts:'dangerously'}),d=preview.window.document;
const button=d.getElementById('language'),list=d.getElementById('language-options');
button.click();assert.equal(button.getAttribute('aria-expanded'),'true');assert.equal(list.hidden,false);
d.getElementById('option-en').click();assert.equal(d.documentElement.lang,'en');assert.equal(button.getAttribute('aria-expanded'),'false');
button.dispatchEvent(new preview.window.KeyboardEvent('keydown',{key:'ArrowDown',bubbles:true}));
button.dispatchEvent(new preview.window.KeyboardEvent('keydown',{key:'ArrowUp',bubbles:true}));
button.dispatchEvent(new preview.window.KeyboardEvent('keydown',{key:'Enter',bubbles:true}));
assert.equal(d.documentElement.lang,'ru');assert.equal(d.getElementById('language-value').textContent,'Русский');
preview.window.close();

const html=fs.readFileSync(path.join(root,'res/slideshow.html'),'utf8');
const css=html.match(/html\[data-glass-app="setup"\] #error-copy-menu\{([^}]*)\}/)[1];
assert.match(css,/padding:0/);assert.match(css,/background:rgba\(/);
assert.match(css,/backdrop-filter:blur\(/);assert.doesNotMatch(css,/gradient\(/);
assert.match(html,/html\[data-glass-app="setup"\] #error-copy-command\{width:100%;margin:0;border-radius:0\}/);
let receive;const errors=[];const virtualConsole=new VirtualConsole();virtualConsole.on('jsdomError',e=>errors.push(e.message));
const dom=new JSDOM(html,{runScripts:'dangerously',url:'https://glassplatform.invalid/',virtualConsole,beforeParse(w){
 w.matchMedia=()=>({matches:true,addEventListener(){},removeEventListener(){}});w.CSS={supports:()=>true};
 w.chrome={webview:{addEventListener(_event,cb){receive=cb},postMessage(){}}};
}});
const win=dom.window,doc=win.document;
receive({data:{type:'init',appMode:'setup',locale:'ru',ui:{errorCopy:'Копировать'}}});
receive({data:{type:'state',page:'error',errorReason:'Ошибка'}});
assert.equal(doc.documentElement.dataset.glassApp,'setup');
const text=doc.getElementById('error-detail');
text.dispatchEvent(new win.MouseEvent('contextmenu',{bubbles:true,clientX:3,clientY:3}));
assert.equal(doc.getElementById('error-copy-menu').hidden,false);
assert.equal(doc.getElementById('error-copy-command').textContent,'Копировать');
win.document.dispatchEvent(new win.KeyboardEvent('keydown',{key:'Escape',bubbles:true}));
assert.equal(doc.getElementById('error-copy-menu').hidden,true);
receive({data:{type:'init',appMode:'unins',locale:'en',ui:{errorCopy:'Copy'}}});
receive({data:{type:'state',page:'error',errorReason:'Error'}});
assert.equal(doc.documentElement.dataset.glassApp,'unins');
assert.deepEqual(errors,[]);win.close();
console.log('PASS: setup acrylic CSS, uninstaller scope, language combobox and copy-menu DOM behavior');
