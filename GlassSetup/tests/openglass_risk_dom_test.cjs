// Production HTML: risk is not corruption, does not prevent removal, and stays visible in selected cards.
const {JSDOM,VirtualConsole}=require('jsdom');
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
let receive;const messages=[],errors=[];const vc=new VirtualConsole();vc.on('jsdomError',e=>errors.push(e));
const dom=new JSDOM(fs.readFileSync(path.join(__dirname,'../res/slideshow.html'),'utf8'),{
 url:'https://glassplatform.invalid/',runScripts:'dangerously',virtualConsole:vc,
 beforeParse(w){w.matchMedia=()=>({matches:true,addEventListener(){}});w.CSS={supports:()=>true};
 w.chrome={webview:{addEventListener(t,cb){receive=cb;},postMessage(m){messages.push(m);}}};}
});
const d=dom.window.document;
const send=(components,locale='ru',extra={})=>receive({data:{type:'state',appMode:'setup',page:'components',locale,components,componentsLoading:false,...extra}});
for(const locale of ['ru','en']){
 const warning=locale==='ru'?'Опасность применения: сбои DWM, чёрный экран, возврат к экрану входа.':'Danger: DWM crashes, black screens, return to sign-in.';
 const og={id:'openglass',title:'OpenGlass',installed:false,checked:true,applySupported:true,operation:'install',
  targetVersion:'3.0.2.3749',targetPayloadVersion:'3.0.2.3749',compatibilityRisk:true,warning};
 send([og],locale);
 const ogAlias=d.querySelector('#components-grid [data-product="openglass"]');
 assert.ok(ogAlias.classList.contains('idle'));
 assert.ok(!ogAlias.classList.contains('compatibility-risk'));
 assert.ok(!ogAlias.classList.contains('has-warning'));
 assert.ok(d.querySelector('#components-installed-grid [data-product="openglass"]').classList.contains('compatibility-risk'));
 // Stable offered payload 3.0.2.4276 must not inherit the older installed
 // release's risk decoration while updating from 3.0.2.3749.
 const stableUpdate={...og,installed:true,operation:'update',installedPayloadVersion:'3.0.2.3749',
  targetVersion:'3.0.2.4276',targetPayloadVersion:'3.0.2.4276',compatibilityRisk:false,offerWarning:'',warning:''};
 send([stableUpdate],locale);
 assert.ok(!d.querySelector('#components-installed-grid [data-product="openglass"]').classList.contains('compatibility-risk'));
 const resources={id:'openglassResources',title:'Resources',installed:false,checked:false,applySupported:true,dependencyMissing:true,operation:'install'};
 send([resources],locale);
 let resourceCard=d.querySelector('#components-grid [data-product="openglassResources"]');
 assert.ok(resourceCard.classList.contains('active'));assert.equal(resourceCard.querySelector('.comp-decision').disabled,false);
 assert.equal(resourceCard.querySelector('.comp-dependency-warning'),null);
 dom.window.commitComponentChoice(d.getElementById('product-openglassResources'),true);
 resourceCard=d.querySelector('#components-installed-grid [data-product="openglassResources"]');
 assert.ok(resourceCard.querySelector('.comp-dependency-warning'));
 assert.ok(!resourceCard.classList.contains('has-warning'));
 assert.equal(d.querySelector('#components-grid .comp-dependency-warning'),null);
 send([{...resources,checked:true,dependencyMissing:false}],locale);
 assert.equal(d.querySelector('.comp-dependency-warning'),null);
 // A forbidden metadata request exposes the same retry control, no install intent.
 const forbidden={id:'openglass',title:'OpenGlass',installed:false,checked:false,applySupported:false,metadataBlocked:true,metadataError:'GitHub HTTP error (403)'};
 send([forbidden],locale);
 let forbiddenCard=d.querySelector('#components-grid [data-product="openglass"]');
 const metadataRetry=forbiddenCard.querySelector('.download-retry');assert.ok(metadataRetry);
 const retryStyle=dom.window.getComputedStyle(metadataRetry);
 assert.equal(retryStyle.left,'50%');assert.equal(retryStyle.top,'50%');
 assert.equal(retryStyle.transform,'translate(-50%, -50%)');assert.equal(retryStyle.width,'44px');
 assert.ok(forbiddenCard.textContent.includes('403'));
 assert.equal(forbiddenCard.querySelector('.comp-decision').disabled,false);
 const prior=messages.length;metadataRetry.click();assert.equal(messages.at(-1),'metadata-retry:openglass');assert.equal(messages.length,prior+1);
 dom.window.commitComponentChoice(d.getElementById('product-openglass'),true);
 assert.equal(d.getElementById('product-openglass').checked,false);
 assert.equal(d.querySelector('#components-installed-grid [data-product="openglass"]'),null);
 const refused=d.getElementById('components-gesture-status');
 assert.ok(refused.textContent.includes('403'));
 assert.ok(refused.classList.contains('warn'));
 send([{...forbidden,installed:true}],locale);
 assert.equal(d.querySelector('#components-installed-grid .metadata-error-label'),null);
 assert.ok(d.querySelector('#components-grid .metadata-error-label').textContent.includes('E403'));
 send([{...forbidden,metadataRetrying:true}],locale);
 assert.equal(d.querySelector('#components-grid .download-retry'),null);
 assert.ok(d.querySelector('#components-grid .card-check-spin .loading-donut'));
 // One retry must not recreate the other 403 cards or restart their border.
 {
  const blocked=id=>({id,title:id,installed:true,checked:false,applySupported:false,metadataBlocked:true,metadataError:'GitHub HTTP error (403)'});
  send([blocked('openglass'),blocked('secureUxTheme')],locale);
  const ogCard=d.querySelector('#components-grid [data-catalog-alias="openglass"]');
  const sutCard=d.querySelector('#components-grid [data-catalog-alias="secureUxTheme"]');
  assert.ok(ogCard&&sutCard);
  send([{...blocked('openglass'),metadataRetrying:true},blocked('secureUxTheme')],locale);
  assert.equal(d.querySelector('#components-grid [data-catalog-alias="openglass"]'),ogCard);
  assert.equal(d.querySelector('#components-grid [data-catalog-alias="secureUxTheme"]'),sutCard);
  assert.equal(ogCard.querySelector('.download-retry'),null);
  assert.ok(ogCard.querySelector('.loading-donut'));
  assert.equal(sutCard.querySelector('.download-retry').disabled,false);
  assert.equal(sutCard.querySelector('.loading-donut'),null);
  assert.ok(ogCard.classList.contains('download-failed')&&sutCard.classList.contains('download-failed'));
  send([{...blocked('openglass'),catalogRetrying:true},{...blocked('secureUxTheme'),catalogRetrying:true}],locale);
  assert.equal(d.querySelector('#components-grid [data-catalog-alias="openglass"]'),ogCard);
  assert.equal(d.querySelector('#components-grid [data-catalog-alias="secureUxTheme"]'),sutCard);
  assert.equal(ogCard.querySelector('.download-retry'),null);
  assert.equal(sutCard.querySelector('.download-retry'),null);
  assert.ok(ogCard.querySelector('.loading-donut')&&sutCard.querySelector('.loading-donut'));
 }
 for(const id of ['openglass','secureUxTheme']){
  const offline={id,title:id,installed:false,checked:false,applySupported:false,metadataBlocked:true,metadataError:'GitHub request failed (12007)'};
  send([offline],locale);
  const card=d.querySelector('#components-grid [data-product="'+id+'"]');
  const play=card.querySelector('.download-retry');
  assert.ok(play,'network-unavailable version check keeps ▶');
  assert.ok(card.textContent.includes('12007'));
  assert.ok(!card.textContent.includes('E403'));
  const prior=messages.length;play.click();
  assert.equal(messages.at(-1),'metadata-retry:'+id);
  assert.equal(messages.length,prior+1);
 }
 send([{...forbidden,metadataBlocked:false,metadataRetrying:false,applySupported:true,targetPayloadVersion:'3.0.2.3749'}],locale);
 assert.equal(d.querySelector('#components-grid .download-retry'),null);
 assert.equal(d.querySelector('#components-grid .comp-decision').disabled,false);
 // Local verified media remains usable while the E403 visuals and retry remain.
 for(const id of ['openglass','secureUxTheme']){
  const local={...forbidden,id,title:id,metadataLocalAvailable:true,applySupported:true,
   targetVersion:'4.0.0',targetPayloadVersion:id==='openglass'?'3.0.2.3749':'',localPackageVersion:'4.0.0',attachedPayloadVersion:id==='openglass'?'3.0.2.3749':'',attachedPackageVersion:'4.0.0'};
  send([local],locale);
  const card=d.querySelector('#components-grid [data-product="'+id+'"]');
  assert.ok(card.querySelector('.metadata-error-label').textContent.includes('E403'));
  assert.ok(card.textContent.includes(locale==='ru'?'на сервере —':'on server —'));
  assert.ok(card.textContent.includes(locale==='ru'?'локально ':'local '));
  assert.ok(!/известная|last known/.test(card.textContent));
  assert.equal(card.querySelector('.comp-decision').disabled,false);
  assert.ok(card.querySelector('.download-retry'));
  const retry=card.querySelector('.download-retry');
  assert.equal(retry.hasAttribute('title'),false);
  retry.dispatchEvent(new dom.window.Event('pointerover',{bubbles:true}));
  const tip=d.getElementById('acrylic-tooltip');assert.equal(tip.hidden,false);
  assert.equal(tip.textContent,locale==='ru'?'Повторить загрузку метаданных':'Retry metadata download');
  assert.equal(d.querySelectorAll('[title]').length,0);
  dom.window.commitComponentChoice(d.getElementById('product-'+id),true);
  assert.equal(d.getElementById('product-'+id).checked,true);
  const planned=d.querySelector('#components-installed-grid [data-product="'+id+'"]');
  assert.equal(planned.querySelector('.metadata-error-label'),null);
  assert.ok(!planned.classList.contains('download-failed'));
  assert.ok(d.querySelector('#components-grid [data-catalog-alias="'+id+'"] .metadata-error-label').textContent.includes('E403'));
 }
 send([og],locale);
 const card=d.querySelector('#components-installed-grid [data-product="openglass"]');
 assert.ok(card.classList.contains('compatibility-risk'));assert.ok(!card.classList.contains('is-broken'));
 const warn=card.querySelector('.comp-warning-button');assert.ok(warn);warn.click();
 assert.ok(d.getElementById('components-warning-dialog').textContent.includes(warning));
 d.getElementById('components-warning-close').click();
 send([{...og,checked:false,compatibilityRisk:false,warning:''}],locale);
 assert.equal(d.querySelectorAll('.compatibility-risk').length,0);
 send([{...og,installed:true,operation:'remove',removeSupported:true}],locale);
 assert.equal(d.querySelectorAll('.compatibility-risk').length,0,'never make removal look like dangerous apply');
 const many=Array.from({length:7},(_,i)=>({id:'p'+i,title:'Product '+i,installed:true,checked:false,applySupported:true,targetVersion:'1.0.0'}));
 send(many,locale);assert.equal(d.querySelectorAll('#installed-foot .c-more').length,0);
 assert.ok(!/ещё|more/.test(d.getElementById('installed-foot').textContent));
 send(many.map(item=>({...item,installed:false})),locale);
 assert.equal(d.getElementById('components-scroll-hint').textContent,'','no redundant available overflow hint');
 const dependent={id:'settings64',title:'GlassSettings',installed:true,checked:false,applySupported:true,warning:'Dependent product retained without its dependency'};
 send([dependent],locale);
 const retained=d.querySelector('#components-installed-grid [data-product="settings64"]');
 assert.ok(retained.querySelector('.comp-warning-button'));
 assert.ok(!retained.classList.contains('has-warning')&&!retained.classList.contains('has-offer'),'kept installed dependencies keep neutral surface');
 const mirror=d.querySelector('#components-grid [data-catalog-alias="settings64"]');
 assert.ok(mirror);assert.ok(!mirror.classList.contains('has-warning'));assert.equal(mirror.querySelector('.comp-warning-button'),null);
 send([{...dependent,installed:false}],locale);
 const availableOnly=d.querySelector('#components-grid [data-product="settings64"]');
 assert.ok(!availableOnly.classList.contains('has-warning'));assert.equal(availableOnly.querySelector('.comp-warning-button'),null);
 const legacy={id:'openglass',title:'OpenGlass',installed:false,checked:false,applySupported:true,operation:'install',legacyWindows:true,offerWarning:locale==='ru'?'Windows старше 11 23H2.':'Windows is older than 11 23H2.'};
 send([legacy],locale);
 const legacyCard=d.querySelector('#components-grid [data-product="openglass"]');
 assert.ok(legacyCard.classList.contains('compatibility-risk'));assert.ok(!legacyCard.classList.contains('has-warning'));
 const damagedLegacy={...legacy,installed:true,broken:true,operation:'repair',installedPayloadVersion:'1.0.0',targetPayloadVersion:'1.0.0'};
 send([damagedLegacy],locale);
 const damagedOffer=d.querySelector('#components-grid [data-catalog-alias="openglass"]');
 assert.ok(damagedOffer.classList.contains('compatibility-risk'));
 assert.equal(damagedOffer.classList.contains('is-broken'),false);
 assert.ok(d.querySelector('#components-installed-grid [data-product="openglass"]').classList.contains('is-broken'));
 send([legacy],locale);
 assert.equal(d.getElementById('components-warning-dialog').hidden,true);
 dom.window.commitComponentChoice(d.getElementById('product-openglass'),true);
 assert.equal(d.getElementById('product-openglass').checked,true);
 assert.equal(d.getElementById('components-warning-dialog').hidden,false);
 assert.ok(d.getElementById('components-warning-text').textContent.includes(legacy.offerWarning));
 d.getElementById('components-warning-close').click();
 const source={id:'x64',title:'Glass',installed:false,checked:false,applySupported:false,applyHint:locale==='ru'?'Нет подходящего источника MSI':'No eligible MSI source'};
 send([source],locale);
 const input=d.getElementById('product-x64'),drag={id:'x64',input,source:'available'};
 const note=dom.window.componentDropText(drag,'installed');assert.equal(note,source.applyHint);
 assert.ok(!/Дождитесь|Wait for/.test(note));
 assert.equal(d.querySelector('#components-grid .comp-decision').disabled,true,'do not bypass the source gate');
 const ids=['openglass','openglassResources','secureUxTheme','x64','settings64'];
 send(ids.map(id=>({id,title:id,checked:true,installed:false,applySupported:true,operation:'install'})),locale);
 assert.deepEqual([...d.querySelectorAll('#components-plan-items li[data-product]')].map(x=>x.dataset.product),
  ['settings64','x64','secureUxTheme','openglassResources','openglass']);
 assert.ok(!/cannot be applied|нельзя применить/.test(d.getElementById('components-plan-notices').textContent));
 send([source],locale,{componentsLoading:true});assert.match(dom.window.componentDropText(drag,'installed'),/Проверяются|Checking/);
 const catalogFail={id:'x64',title:'Glass',installed:false,checked:false,applySupported:true,operation:'install',
  targetVersion:'1.2.3',remoteVersion:'1.2.3',catalogBlocked:true,catalogError:'GitHub request failed (12007)',
  catalogHint:locale==='ru'?'Проверка выпуска не выполнена. Локальные проверенные пакеты сохраняют доверие.':'The release check did not finish. Verified local packages stay trusted.',
  catalogRetryLabel:locale==='ru'?'Повторить проверку':'Retry check'};
 send([catalogFail],locale);
 const catalogCard=d.querySelector('#components-grid [data-product="x64"]');
 const catalogNote=catalogCard.querySelector('.catalog-check-note');
 assert.ok(catalogNote.classList.contains('metadata-error-label'));
 const catalogStyle=dom.window.getComputedStyle(catalogNote);
 assert.equal(catalogStyle.top,'50%');
 assert.equal(catalogStyle.textAlign,'center');
 assert.equal(catalogStyle.transform,'translateY(-50%)');
 assert.ok(catalogStyle.bottom==='auto'||catalogStyle.bottom==='');
 assert.equal(catalogStyle.color,'rgb(240, 215, 164)');
 assert.equal(catalogNote.textContent,locale==='ru'?'Проверка выпуска не выполнена (12007)':'The release check did not finish (12007)');
 assert.ok(!/сохраняют доверие|stay trusted/.test(catalogNote.textContent));
 assert.equal(dom.window.getComputedStyle(catalogCard.querySelector('.c-meta')).visibility,'hidden');
 const catalogRetry=catalogCard.querySelector('.download-retry');
 assert.equal(catalogRetry.dataset.tooltip,locale==='ru'?'Повторить':'Retry');
 assert.equal(catalogRetry.getAttribute('aria-label'),catalogRetry.dataset.tooltip);
 assert.ok(!/12007|сохраняют доверие|stay trusted|Повторить проверку|Retry check/.test(catalogRetry.dataset.tooltip));
 const shared=id=>({...catalogFail,id,title:id});
 send([shared('x64'),shared('settings64')],locale);
 const sharedX64=d.querySelector('#components-grid [data-product="x64"]');
 const sharedSettings=d.querySelector('#components-grid [data-product="settings64"]');
 assert.ok(sharedX64.querySelector('.download-retry')&&sharedSettings.querySelector('.download-retry'));
 send([{...shared('x64'),catalogRetrying:true},{...shared('settings64'),catalogRetrying:true}],locale);
 assert.equal(d.querySelector('#components-grid [data-product="x64"]'),sharedX64,'shared recheck must not rebuild cards');
 assert.equal(d.querySelector('#components-grid [data-product="settings64"]'),sharedSettings);
 assert.equal(sharedX64.querySelector('.download-retry'),null);
 assert.equal(sharedSettings.querySelector('.download-retry'),null);
 assert.ok(sharedX64.querySelector('.card-check-spin .loading-donut'));
 assert.ok(sharedSettings.querySelector('.card-check-spin .loading-donut'));
 assert.equal(sharedX64.querySelector('.catalog-check-note').textContent,catalogNote.textContent);
 send([shared('x64'),shared('settings64')],locale);
 assert.ok(d.querySelector('#components-grid [data-product="x64"] .download-retry'));
 assert.equal(d.querySelector('#components-grid .card-check-spin'),null);
}
assert.deepEqual(errors,[]);dom.window.close();console.log('PASS: risk red-state/icon/dialog, removal/undo, no installed overflow hint, unavailable vs pending source diagnostics and gate retained');
