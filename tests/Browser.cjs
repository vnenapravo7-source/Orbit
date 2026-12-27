// node tests/Browser.cjs [output-dir]. Runs against isolated local fixtures only.
// Requires playwright and Chromium. No browser profile or external site needed.
const {chromium}=require('playwright');
const fs=require('node:fs/promises');
const path=require('node:path');
const assert=require('node:assert/strict');
const root=path.resolve(__dirname,'../modules/layout/browser');
const site='https://forms.example', popup='https://extension.invalid';
const fixture='<!doctype html><meta charset="utf-8"><h1>Заказ</h1><p>Пробный период, затем 350 ₽ в месяц. Автопродление.</p>' +
    '<form><input id="first" autocomplete="given-name" required><input id="last" autocomplete="family-name">' +
    '<input type="email" placeholder="Почта" id="mail"><input id="town" autocomplete="address-level2">' +
    '<label><input id="offers" type="checkbox" checked>Подписаться на рассылку</label><input type="checkbox" checked hidden>' +
    '<input type="password" id="password"><input id="sms" autocomplete="one-time-code"><input id="card" placeholder="Карта">' +
    '<input id="invisible" style="opacity:0"><input id="hidden" hidden><textarea id="message"></textarea></form>' +
    '<form action="https://other.invalid"><input id="external" autocomplete="given-name"></form><p contenteditable id="editable">hello</p>';
const config={mode:2,sites:[site],forms:true,spelling:true,translate:true,audit:true,draft:true,model:false,explain:true};
async function run() {
    const manifest=JSON.parse(await fs.readFile(path.join(root,'manifest.json')));
    assert.deepEqual(manifest.permissions.sort(),['activeTab','scripting','storage']);
    assert(!manifest.host_permissions && !manifest.content_scripts && !manifest.background);
    const browser=await chromium.launch({executablePath:process.env.CHROMIUM || undefined});
    try {
        const context=await browser.newContext({viewport:{width:416,height:600}});
        await context.route('**/*',async route=>{
            const url=new URL(route.request().url());
            if(url.origin===site) return route.fulfill({contentType:'text/html',body:fixture});
            if(url.origin!==popup) return route.abort();
            if(url.pathname==='/policy.json') return route.fulfill({json:config});
            return route.fulfill({path:path.join(root,path.basename(url.pathname))});
        });
        const page=await context.newPage(), panel=await context.newPage();
        const errors=[];
        for(const target of [page,panel]) target.on('pageerror',err=>errors.push(err.message));
        await page.goto(site+'/create');
        await page.addScriptTag({path:path.join(root,'page.js')});
        await panel.exposeFunction('invoke',args=>page.evaluate(params=>onPage(...params),args));
        await panel.addInitScript(activeUrl=>{
            const storage=key=>({
                async get(names) {return Object.fromEntries([].concat(names).map(k=>[k,JSON.parse(sessionStorage.getItem(key+k))]));},
                async set(items) {for(const [k,v] of Object.entries(items))sessionStorage.setItem(key+k,JSON.stringify(v));},
                async remove(name) {sessionStorage.removeItem(key+name);},
                async clear(){for(const k of Object.keys(sessionStorage))if(k.startsWith(key))sessionStorage.removeItem(k);}
            });
            window.chrome={runtime:{getURL:name=>location.origin+'/'+name},
                tabs:{query:async()=>[{id:1,url:activeUrl}]},
                storage:{local:storage('local.'),session:storage('session.')},
                scripting:{executeScript:async opt=>[{result:await window.invoke(opt.args)}]}};
        },site+'/create');
        await panel.goto(popup+'/popup.html');
        const click=async selector=>{
            await panel.locator(selector).click();
            await panel.locator(selector+':enabled').waitFor({timeout:2000});
        };
        const tab=name=>click('[data-page='+name+']');
        const status=()=>panel.locator('#status').textContent();
        const read=id=>panel.locator('#'+id).inputValue();
        const command=(name,arg=null)=>page.evaluate(([op,value])=>onPage({origin:location.origin,path:location.pathname},op,value),[name,arg]);
        await panel.locator('#actions:enabled').waitFor({timeout:3000});
        await panel.locator('[data-page=security].warning').waitFor({timeout:3000});
        assert.match(await panel.locator('#alerts').textContent(),/списании/);
        assert.equal(await read('text'),'');
        assert.equal(await panel.evaluate(()=>swap('Ghbdtn? rfr ltkf&')),'Привет, как дела?');
        assert.equal(await panel.evaluate(()=>swap('Привет, как дела?')),'Ghbdtn? rfr ltkf&');
        assert.equal(await panel.evaluate(()=>meetingDate('Завтра в 15:10',new Date(2028,1,28,10))),'2028-02-29T15:10');
        assert(await panel.evaluate(()=>appointment('2028-02-29T15:10','Title\r\nATTENDEE:a').includes('TRIGGER:-PT10M')));
        assert(!await panel.evaluate(()=>appointment('2028-02-29T15:10','Title\r\nATTENDEE:a').includes('\nATTENDEE:')));
        assert.match(await panel.evaluate(()=>polite('Сделай срочно!!!')), /пожалуйста/);
        assert.match(await panel.evaluate(()=>extract('Привет. Пришлите ответ завтра. Будем ждать.',false)),/ответ/);
        for (const id of ['password','sms','invisible','card','hidden','external']) {
            const result=await page.evaluate(id=>{
                const el=document.getElementById(id);
                el.value='test'; el.focus(); el.select();
                return onPage({origin:location.origin,path:location.pathname},'read');
            },id);
            assert(result.error,id);
        }
        await page.fill('#message','ghbdtn');
        await page.locator('#message').selectText();
        await click('#read');
        assert.equal(await read('text'),'ghbdtn');
        await click('#swap'); await click('#put');
        assert.equal(await page.inputValue('#message'),'привет');
        await click('#save'); await panel.fill('#text','test'); await click('#restore');
        assert.equal(await read('text'),'привет');
        await click('#forget'); await click('#restore'); assert.match(await status(),/Нет сохран/);
        config.offer=true;
        await page.locator('#message').selectText();
        await panel.reload();
        await panel.waitForFunction(()=>document.querySelector('#text').value==='привет',null,{timeout:3000});
        await panel.selectOption('#language','de');
        await panel.waitForFunction(()=>sessionStorage.getItem('session.lang@https://forms.example')==='"de"');
        await panel.reload();
        await panel.waitForFunction(()=>document.querySelector('#text').value==='привет');
        assert.equal(await read('language'),'de');
        await panel.evaluate(()=>{
            window.Translator={availability:async()=>'downloadable',create:async({monitor,sourceLanguage,targetLanguage})=>{
                const events=new EventTarget();
                monitor(events);
                events.dispatchEvent(Object.assign(new Event('downloadprogress'),{loaded:0.35}));
                window.progress=document.getElementById('status').textContent;
                return {translate:async input=>sourceLanguage+'-'+targetLanguage+' '+input,destroy(){window.cleaned=true;}};
            }};
        });
        await click('#foreign');
        assert.equal(await read('text'),'ru-de привет');
        assert.equal(await page.inputValue('#message'),'привет');
        assert(await panel.evaluate(()=>window.cleaned && window.progress.includes('35%')));
        await click('#undo');
        await page.locator('#password').focus();
        await page.locator('#password').selectText();
        await panel.reload();
        await panel.locator('[data-page=security].warning').waitFor({timeout:3000});
        assert.equal(await read('text'),'');
        await page.locator('#message').selectText();
        await click('#read');
        await tab('security'); await click('#audit');
        const info=await panel.locator('#alerts').textContent();
        for(const term of ['350','другом сайте','невидимых','согласий','пробный период','списании']) assert(info.includes(term),info);
        await tab('forms'); await click('#check');
        assert.match(await panel.locator('#issues').textContent(),/нужно заполнить/);
        for(const id of ['given','family','city','mail']) await panel.fill('#'+id,id==='mail'?'a@example.org':'тест');
        await click('#profile'); await click('#fill');
        assert.equal(await page.inputValue('#first'),'тест');
        assert.equal(await page.inputValue('#mail'),'a@example.org');
        assert.equal(await page.inputValue('#external'),'test');
        await click('#preserve'); await page.fill('#message',''); await page.fill('#first','новое');
        await click('#recover');
        assert.equal(await page.inputValue('#message'),'привет');
        assert.equal(await page.inputValue('#first'),'новое');
        const saved=await command('preserve');
        assert(saved.items.every(o=>!o.key.includes('password') && !o.key.includes('sms') && !o.key.includes('invisible')));
        await click('#wipe'); await click('#recover'); assert.match(await status(),/нет сохран/);
        for(const theme of ['light','dark']) {
            await panel.emulateMedia({colorScheme:theme});
            for(const view of ['write','security','forms','notes']) {
                await tab(view);
                assert(await panel.evaluate(()=>document.body.scrollWidth<=416),view);
                if(process.argv[2]) await panel.screenshot({path:path.join(process.argv[2],view+'-'+theme+'.png'),fullPage:true});
            }
        }
        config.forms=false;
        await tab('forms');await click('#fill');assert.match(await status(),/отключена/);
        config.audit=false;
        config.offer=false;
        await panel.reload();
        await panel.locator('#actions:enabled').waitFor();
        await tab('security');
        assert(!await panel.locator('#audit').isVisible());
        assert(await panel.locator('#method').isVisible());
        assert.equal(await read('text'),'');
        config.mode=0;
        await panel.reload(); await panel.locator('#actions:disabled').waitFor({state:'attached'});
        assert(!await panel.locator('#read').isVisible());
        await page.evaluate(()=>history.pushState(null,'','/other'));
        assert((await page.evaluate(()=>onPage({origin:location.origin,path:'/create'},'read'))).error);
        assert.deepEqual(errors,[]);
        console.log('OK · isolated Chromium · 4 panels × 2 themes, opt-in selection, session language, mock Translator, privacy, form recovery, audit, calendar and layout');
    } finally {await browser.close();}
}
run().catch(e=>{console.error(e);process.exitCode=1;});
