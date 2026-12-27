'use strict';
const ui=id=>document.getElementById(id);
const editor=ui('text'), statusLine=ui('status');
let tabId, where, policy, selected='', previous='', pageKey;
const storage=chrome.storage.session;
const contact=['given','family','city','mail'];
const key=name=>name+'@'+where.origin;
const allowed=(p,url)=>url.protocol==='https:' && !url.username && !url.password &&
    (p.mode===1 || (p.mode===2 && Array.isArray(p.sites) && p.sites.includes(url.origin)));
const rules=async()=>await (await fetch(chrome.runtime.getURL('policy.json'),{cache:'no-store'})).json();
function bind(id,run) {
    ui(id).onclick=async () => {
        const button=ui(id);
        button.disabled=true;
        try {
            statusLine.textContent='';
            await run();
        } catch(e) { statusLine.textContent=e.message || 'Действие недоступно.'; }
        finally {button.disabled=false;}
    };
}
async function action(name,arg=null,optional=false) {
    const current=await rules();
    const [active]=await chrome.tabs.query({active:true,currentWindow:true});
    if (active?.id!==tabId || !allowed(current,new URL(active.url)) ||
        (await chrome.storage.local.get('disabled')).disabled)
        throw new Error('Вкладка или разрешения изменились. Откройте помощник заново.');
    if (['preserve','recover','fill','check'].includes(name) && !current.forms ||
        ['preserve','recover'].includes(name) && !current.draft || name==='audit' && !current.audit ||
        name==='read' && optional && !current.offer)
        throw new Error('Эта функция отключена в sTools.');
    const [frame]=await chrome.scripting.executeScript({target:{tabId},func:onPage,args:[where,name,arg]});
    const result=frame?.result;
    if (optional && result?.error) return null;
    if (!result || result.error) throw new Error(result?.error || 'Нет доступа к странице.');
    return result;
}
function replace(value,message='') {
    if (typeof value!=='string' || value.length>16000) throw new Error('Результат больше 16 000 символов.');
    if(value!==editor.value) {previous=editor.value; editor.value=value;}
    statusLine.textContent=message;
}
function text() {
    if (!editor.value.trim()) throw new Error('Сначала получите выделение или введите текст.');
    return editor.value;
}
async function transform(fn) {
    const input=text();
    statusLine.textContent='Подготовка на устройстве…';
    const result=await fn(input);
    if (editor.value!==input) throw new Error('Текст изменился. Повторите действие.');
    replace(result);
}
function profile() { return Object.fromEntries(contact.map(id=>[id,ui(id).value.trim()])); }
async function initialize() {
    policy=await rules();
    const [tab]=await chrome.tabs.query({active:true,currentWindow:true});
    const url=new URL(tab?.url || 'about:blank');
    ui('site').textContent='Доступ выключен для этой страницы. Настройки находятся в sTools.';
    if (!allowed(policy,url)) return;
    tabId=tab.id;
    where={origin:url.origin,path:url.pathname};
    ui('site').textContent=where.origin;
    const disabled=(await chrome.storage.local.get('disabled')).disabled===true;
    ui('off').disabled=false;
    ui('off').textContent=disabled?'Включить':'Отключить';
    bind('off',async()=>{
        await chrome.storage.local.set({disabled:!disabled});
        if (!disabled) await storage.clear();
        location.reload();
    });
    if (disabled) return;
    pageKey=key('form')+':'+Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256',new TextEncoder().encode(where.path)))).join('-');
    const data=await storage.get(['profile',key('method'),key('lang')]);
    ui('actions').disabled=false;
    document.querySelectorAll('nav button').forEach(button=>{
        button.hidden=(button.dataset.page==='security' && !policy.audit && !policy.draft) || (button.dataset.page==='forms' && !policy.forms);
        button.onclick=()=>{
            document.querySelectorAll('nav button').forEach(el=>el.setAttribute('aria-pressed',el===button));
            document.querySelectorAll('section').forEach(el=>el.hidden=el.id!==button.dataset.page);
            ui('manual').value='';
            statusLine.textContent='';
        };
    });
    ui('translations').hidden=!policy.translate;
    ui('analysis').hidden=!policy.explain;
    ui('auditBox').hidden=!policy.audit;
    ui('spelling').hidden=!policy.spelling;
    ui('draft').hidden=ui('snapshot').hidden=ui('signin').hidden=!policy.draft;
    bind('read',async()=>{selected=(await action('read')).value; replace(selected);});
    bind('put',async()=>{
        if(!selected) throw new Error('Нажмите «Взять выделение» перед правкой.');
        await action('put',{before:selected,after:text()});
        selected='';
        statusLine.textContent='Текст заменён. Отправьте его самостоятельно.';
    });
    bind('swap',()=>replace(swap(text())));
    bind('clean',()=>replace(text().replace(/[ \t]+/g,' ').trim()));
    bind('copy',async()=>{await navigator.clipboard.writeText(text());statusLine.textContent='Скопировано.';});
    bind('undo',()=>replace(previous));
    ui('spell').onchange=()=>{editor.spellcheck=policy.spelling && ui('spell').checked; editor.focus();};
    if (policy.translate) {
        const language=ui('language');
        if ([...language.options].some(o=>o.value===data[key('lang')])) language.value=data[key('lang')];
        language.onchange=async()=>{
            try { await storage.set({[key('lang')]:language.value}); }
            catch { statusLine.textContent='Не удалось запомнить язык до закрытия браузера.'; }
        };
        const progress=value=>{statusLine.textContent='Загрузка языковой модели на устройство · '+value+'%';};
        bind('ru',()=>transform(value=>translate(value,language.value,'ru',progress)));
        bind('foreign',()=>transform(value=>translate(value,'ru',language.value,progress)));
    }
    bind('intent',()=>replace(extract(text(),false),'Предложения с вопросами, просьбами или сроками.'));
    bind('tone',()=>{const result=polite(text()); replace(result,result===editor.value?'Резких фраз по локальному словарю не найдено.':'Проверьте формулировку перед отправкой.');});
    bind('reviews',()=>transform(value=>brief(value,policy.model)));
    bind('save',async()=>{
        await storage.set({[key('draft')]:text()});
        statusLine.textContent='Текст сохранён для этого сайта до закрытия браузера.';
    });
    bind('restore',async()=>{
        const draft=(await storage.get(key('draft')))[key('draft')];
        if (!draft) throw new Error('Нет сохранённого черновика.');
        replace(draft);
    });
    bind('forget',async()=>{await storage.remove(key('draft'));statusLine.textContent='Черновик удалён.';});
    const inspect=async()=>{
        const {alerts}=await action('audit');
        const siteTab=document.querySelector('[data-page=security]');
        siteTab.textContent=alerts.length?'Сайт · '+alerts.length:'Сайт';
        siteTab.classList.toggle('warning',alerts.length>0);
        ui('alerts').textContent=alerts.length?alerts.map(s=>'• '+s).join('\n'):'Явных признаков по локальным правилам не найдено.';
    };
    bind('audit',inspect);
    ui('method').value=data[key('method')] || '';
    bind('remember',async()=>{
        const selected=ui('method').value;
        if(selected) await storage.set({[key('method')]:selected}); else await storage.remove(key('method'));
        statusLine.textContent=selected?'Способ входа сохранён.':'Способ входа удалён.';
    });
    bind('check',async()=>{
        const {total,invalid}=await action('check');
        ui('issues').textContent='Проверено полей · '+total+(invalid.length?'\n'+invalid.join('\n'):'\nОшибок по правилам страницы не найдено.');
    });
    if (policy.forms && data.profile) contact.forEach(id=>ui(id).value=data.profile[id]||'');
    bind('profile',async()=>{
        if(!ui('mail').reportValidity()) return;
        await storage.set({profile:profile()});
        statusLine.textContent='Профиль сохранён для этого сеанса браузера.';
    });
    bind('clearProfile',async()=>{
        await storage.remove('profile');
        contact.forEach(id=>ui(id).value='');
        statusLine.textContent='Профиль удалён.';
    });
    bind('fill',async()=>{
        if (!ui('mail').reportValidity()) return;
        const {count}=await action('fill',profile());
        ui('issues').textContent='Заполнено полей · '+count+'. Проверьте перед отправкой.';
    });
    bind('preserve',async()=>{
        const {items}=await action('preserve');
        await storage.set({[pageKey]:items});
        statusLine.textContent='Сохранено полей · '+items.length;
    });
    bind('recover',async()=>{
        const items=(await storage.get(pageKey))[pageKey];
        if (!items) throw new Error('Для этой страницы нет сохранённой формы.');
        const {count}=await action('recover',items);
        statusLine.textContent='Восстановлено полей · '+count;
    });
    bind('wipe',async()=>{await storage.remove(pageKey);statusLine.textContent='Сохранённая анкета удалена.';});
    bind('detect',()=>{ui('date').value=meetingDate(text());});
    bind('calendar',()=>{
        const href=URL.createObjectURL(new Blob([appointment(ui('date').value,ui('meeting').value)],{type:'text/calendar;charset=utf-8'}));
        const link=document.createElement('a');
        link.download='meeting.ics'; link.href=href; link.click();
        setTimeout(()=>URL.revokeObjectURL(href),3000);
    });
    bind('digits',async()=>{
        const code=ui('manual').value.replace(/[\s-]/g,'');
        if(!/^\d{4,10}$/.test(code)) throw new Error('Введите от 4 до 10 цифр.');
        await navigator.clipboard.writeText(code);
        ui('manual').value='';
        statusLine.textContent='Скопировано в буфер обмена.';
    });
    // Both actions still require the user's explicit invocation of activeTab.
    // No persistent site access, event listeners on the page, or message logs.
    const offered=policy.offer ? action('read',null,true).then(found=>{
        if (found && !editor.value && !previous && !selected) {
            selected=found.value;
            replace(selected);
        }
    }) : null;
    await Promise.all([offered,policy.audit ? inspect() : null]).catch(error=>{
        statusLine.textContent=error.message;
    });
}
initialize().catch(e=>{ui('site').textContent='Настройки недоступны. Подготовьте расширение в sTools.';statusLine.textContent=e.message;});
