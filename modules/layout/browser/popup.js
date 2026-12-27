'use strict';
const ui = id => document.getElementById(id);
const editor = ui('text');
const statusLine = ui('status');
let tabId, origin, policy;
function bind(id, run) {
    ui(id).onclick = async () => {
        try {
            statusLine.textContent = '';
            await run();
        } catch (error) {
            statusLine.textContent = error.message || 'Действие недоступно';
        }
    };
}
// Inject only for this click. Do not register event handlers in the page.
function inspect(expected, check) {
    if (location.origin !== expected) return { error: 'Страница изменилась. Откройте помощник снова.' };
    const source = document.activeElement;
    const safe = el => {
        if (!el.matches('textarea,input[type="text"],input:not([type]),input[type="search"]')) return false;
        const hints = [el.name,el.id,el.autocomplete,el.placeholder,el.getAttribute('aria-label'),...[...(el.labels || [])].map(label=>label.textContent)].join(' ');
        return !/(pass|secret|code|pin|otp|card|token|cc-|cvv|cvc|password|credential|security|парол|секрет|код|карт)/i.test(hints)
            && !el.closest('[aria-hidden="true"],[inert],[hidden]') && getComputedStyle(el).visibility === 'visible'
            && !el.disabled && !el.readOnly && el.getClientRects().length > 0;
    };
    if (check) {
        const fields = [...document.querySelectorAll('input,textarea')].filter(safe);
        return { total: fields.length, invalid: fields.filter(x => !x.validity.valid).length };
    }
    let value;
    if (source.matches('input,textarea')) {
        if (!safe(source)) return { error: 'Доступ к этому полю закрыт.' };
        value = source.value.slice(source.selectionStart, source.selectionEnd);
    } else {
        const selection = window.getSelection();
        if (!selection || selection.isCollapsed) return { error: 'Сначала выделите текст.' };
        const guarded = 'input,textarea,[role="textbox"],[contenteditable],[aria-hidden="true"],[inert],[hidden]';
        if (source.shadowRoot || source.closest(guarded) || selection.rangeCount !== 1)
            return { error: 'Вставьте выделение в помощник вручную.' };
        const range = selection.getRangeAt(0);
        const container = range.commonAncestorContainer;
        const parent = container.nodeType === 1 ? container : container.parentElement;
        if (!parent || parent.closest(guarded) ||
            [...parent.querySelectorAll(guarded)].some(el=>range.intersectsNode(el)))
            return { error: 'Вставьте выделение в помощник вручную.' };
        value = selection.toString();
    }
    if (!value || value.length > 16000) return { error: 'Выделите от 1 до 16 000 символов.' };
    return { value };
}
async function inspectTab(check) {
    const [frame] = await chrome.scripting.executeScript({target:{tabId},func:inspect,args:[origin,check]});
    const result = frame?.result;
    if (!result || result.error) throw new Error(result?.error || 'Нет доступа к странице');
    if (check) statusLine.textContent = 'Доступных текстовых полей ' + result.total + ', ошибок по правилам страницы ' + result.invalid + '.';
    else editor.value = result.value;
}
async function translate(target) {
    if (!editor.value.trim()) throw new Error('Сначала добавьте текст.');
    if (!globalThis.Translator) throw new Error('В этом браузере нет встроенного Translator API.');
    const input = editor.value;
    statusLine.textContent = 'Подготовка локальной модели…';
    const model = await Translator.create({ sourceLanguage: target === 'ru' ? 'en':'ru',targetLanguage:target });
    try {
        const output = await model.translate(input);
        if (input !== editor.value) throw new Error('Текст изменился. Повторите перевод.');
        editor.value = output;
        statusLine.textContent = 'Перевод готов.';
    } finally { model.destroy(); }
}
function swap(input) {
    const en = "qwertyuiop[]asdfghjkl;'zxcvbnm,.`QWERTYUIOP{}ASDFGHJKL:\"ZXCVBNM<>~";
    const ru = 'йцукенгшщзхъфывапролджэячсмитьбюёЙЦУКЕНГШЩЗХЪФЫВАПРОЛДЖЭЯЧСМИТЬБЮЁ';
    const [left,right] = /[а-яё]/i.test(input) ? [ru,en] : [en,ru];
    return Array.from(input, c => right[left.indexOf(c)] ?? c).join('');
}
async function initialize() {
    policy = await (await fetch(chrome.runtime.getURL('policy.json'))).json();
    const [tab] = await chrome.tabs.query({active:true,currentWindow:true});
    const url = new URL(tab.url);
    tabId = tab.id;
    origin = url.origin;
    const allowed = url.protocol === 'https:' && (policy.mode === 1 ||
        (policy.mode === 2 && policy.sites.includes(origin)));
    ui('site').textContent = allowed ? origin : 'Доступ выключен для этой страницы. Настройки находятся в sTools.';
    if (!allowed) return;
    const disabled = (await chrome.storage.local.get('disabled')).disabled === true;
    ui('off').disabled = false;
    ui('off').textContent = disabled ? 'Включить по запросу' : 'Отключить в браузере';
    bind('off',async () => {
        await chrome.storage.local.set({disabled:!disabled});
        if (!disabled) await chrome.storage.session.clear();
        window.close();
    });
    if (disabled) return;
    ui('actions').disabled = false;
    ui('spelling').hidden = !policy.spelling;
    if (policy.spelling) ui('spell').onchange = () => {
        editor.spellcheck = ui('spell').checked;
        editor.focus();
    };
    ui('translations').hidden = !policy.translate;
    ui('draft').hidden = !policy.draft;
    ui('check').hidden = !policy.forms;
    bind('read', () => inspectTab(false));
    if (policy.forms) bind('check', () => inspectTab(true));
    if (policy.translate) { bind('ru',()=>translate('ru')); bind('en',()=>translate('en')); }
    bind('swap',()=>{editor.value=swap(editor.value);});
    bind('clean',()=>{editor.value=editor.value.replace(/[ \t]+/g,' ').trim();});
    bind('copy',async()=>{await navigator.clipboard.writeText(editor.value);statusLine.textContent='Скопировано.';});
    if (policy.draft) {
        bind('save', async () => {
            if (!editor.value || editor.value.length > 16000) throw new Error('Нужно от 1 до 16 000 символов.');
            await chrome.storage.session.set({[origin]:editor.value});
            statusLine.textContent='Черновик сохранён для этого сайта.';
        });
        bind('restore',async()=>{
            const value=(await chrome.storage.session.get(origin))[origin];
            if (!value) throw new Error('Черновика нет.');
            editor.value=value;
        });
        bind('forget',async()=>{await chrome.storage.session.remove(origin);statusLine.textContent='Черновик удалён.';});
    }
}
initialize().catch(()=>{ui('site').textContent='Страница недоступна. Откройте обычный сайт HTTPS.';});
