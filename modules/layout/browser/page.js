'use strict';
// This function runs once, in the top frame's isolated world. No DOM observers,
// handlers, networking, cookies, clipboard access, or extension storage here.
function onPage(where, action, arg) {
    if (location.origin !== where.origin || location.protocol !== 'https:' ||
        location.pathname !== where.path || top !== self)
        return { error: 'Страница изменилась. Откройте помощник снова.' };
    const muted = '[aria-hidden="true"],[inert],[hidden]';
    const visible = el => {
        if (!el || el.closest(muted) || !el.getClientRects().length) return false;
        if (el.checkVisibility && !el.checkVisibility({opacityProperty:true,visibilityProperty:true})) return false;
        const style = getComputedStyle(el), rect = el.getBoundingClientRect();
        return style.visibility === 'visible' && style.opacity !== '0' && rect.width > 1 && rect.height > 1;
    };
    const hint = el => [el.name,el.id,el.autocomplete,el.placeholder,el.getAttribute('aria-label'),
        ...Array.from(el.labels || [], label=>label.textContent.slice(0,120))].join(' ');
    const unsafe = /pass|secret|code|\bpin|pin[_-]|otp|card|token|cc-|cvv|cvc|payment|credential|security|private|ssn|passport|login|account|банк|пин|парол|секрет|код|карт|сч[её]т|паспорт|кошел|ключ|логин/i;
    const safe = (el,profile=false) => {
        if (!el || !(el.matches('textarea,input[type="text"],input:not([type]),input[type="search"]') ||
            (profile && el.matches('input[type=email]')))) return false;
        if (el.matches(':disabled,[readonly],[aria-disabled=true],[aria-readonly=true]') ||
            /^(off|one-time-code|.*password)$/i.test(el.autocomplete) || unsafe.test(hint(el))) return false;
        return visible(el) && (!el.form || (el.form.method !== 'dialog' &&
            new URL(el.form.action || location.href,location.href).origin === location.origin));
    };
    const ordinary = s => !/(?:\d[ -]?){12}|^\s*\d{4,8}\s*$|(?:otp|password|пароль|код)\s*[:=]?\s*\S{4,}/i.test(s);
    const description = el => ((el.labels?.[0]?.textContent || el.getAttribute('aria-label') ||
        el.placeholder || el.name || el.id || 'Поле').trim().slice(0,55)).replace(/\s+/g,' ');
    const set = (el,value) => {
        if (typeof value !== 'string' || value.length > 16000 || (el.maxLength >= 0 && value.length > el.maxLength)) return false;
        const proto = el instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
        Object.getOwnPropertyDescriptor(proto,'value').set.call(el,value);
        el.dispatchEvent(new Event('input',{bubbles:true}));
        el.dispatchEvent(new Event('change',{bubbles:true}));
        return true;
    };
    if (action === 'audit') {
        const alerts = new Set();
        const host = location.hostname;
        if (/(^|\.)xn--/.test(host)) alerts.add('Имя содержит международные символы. Сверьте написание адреса.');
        if (/^\d+(?:\.\d+){3}$|^\[/.test(host)) alerts.add('В адресе указан IP. Проверьте владельца до оплаты.');
        if (host.split('.').length>5 || host.length>65) alerts.add('Длинный адрес. Проверьте основное имя сайта.');
        if (location.username || location.password) alerts.add('В адресе есть данные перед знаком @.');
        for (const form of Array.from(document.forms).slice(0,100)) {
            const to = new URL(form.action || location.href,location.href);
            if (to.protocol!=='https:') alerts.add('Форма отправляет данные без защиты HTTPS.');
            else if (to.origin !== location.origin) alerts.add('Получатель формы на другом сайте · '+to.host.slice(0,100));
            if (form.method==='get' && form.querySelector('input[type=password]'))
                alerts.add('При отправке формы пароль может попасть в адрес страницы.');
        }
        let hidden = 0, selected = 0;
        for (const el of Array.from(document.querySelectorAll('input[type=checkbox]:checked,[role=checkbox][aria-checked=true]')).slice(0,200)) {
            if (!visible(el)) hidden++;
            else if (/рассылк|реклам|подпис|автопрод|продл|оплат|страхов|платн|marketing|newsletter|renew|subscribe/i.test(hint(el))) selected++;
        }
        if (hidden) alerts.add('Отмечено невидимых галочек · '+hidden+'. У сайта могут быть свои элементы управления.');
        if (selected) alerts.add('Уже отмечено согласий на услуги или рассылки · '+selected+'.');
        // Report categories only. Do not copy page contents into storage.
        const text = (document.body?.innerText || '').slice(0,200000);
        if (/авто(?:матическ\S*\s*)?(?:плат[её]ж|продл|списан)|продл\S* автоматически|auto[ -]?(?:renew|bill)|recurring|unless (?:you )?cancel/i.test(text))
            alerts.add('Есть условие об автоматическом списании или продлении.');
        if (/пробн\S* (?:срок|период|верси)|бесплатно.{0,30}(?:далее|затем|потом)|free trial|trial period/i.test(text))
            alerts.add('Есть пробный период. Проверьте дату первого платежа.');
        const price = text.match(/(?:[$€£₽]\s*)?\d{1,6}(?:[.,]\d{1,2})?\s*(?:₽|€|\$|руб\.?|RUB|USD|EUR)?\s*(?:\/|в |per |кажд\S* )\s*(?:месяц|мес\.?|год|недел\S*|month|week|year)/ig);
        if (price) alerts.add('Возможная периодическая плата · '+[...new Set(price)].slice(0,4).join(', '));
        return { alerts:[...alerts].slice(0,12) };
    }
    const source = document.activeElement;
    if (action === 'read' || action === 'put') {
        const blocked = 'Доступ к этому полю закрыт.';
        const changed = 'Выделение изменилось. Снова выделите текст на странице.';
        let value;
        if (!source || source.shadowRoot) return {error:blocked};
        if (source.matches('input,textarea')) {
            if (!safe(source)) return {error:blocked};
            const start = source.selectionStart, end = source.selectionEnd;
            value = source.value.slice(start,end);
            if (action==='put') {
                if (!value || value!==arg.before || !arg.after) return {error:changed};
                const whole = source.value;
                if (!set(source,whole.slice(0,start)+arg.after+whole.slice(end))) return {error:'Текст не помещается в поле.'};
                if (source.isConnected) source.setSelectionRange(start,start+arg.after.length);
                return {written:true};
            }
        } else {
            const selection = window.getSelection();
            if (!selection || selection.rangeCount!==1 || selection.isCollapsed) return {error:changed};
            const range=selection.getRangeAt(0), part=range.commonAncestorContainer;
            const parent = part.nodeType===1 ? part : part.parentElement;
            const guard='input,textarea,'+muted;
            if (!visible(parent) || parent.closest(guard) ||
                [...parent.querySelectorAll(guard)].some(el=>range.intersectsNode(el))) return {error:blocked};
            const editable = parent.closest('[contenteditable],[role=textbox]');
            if (editable && (!editable.isContentEditable || !visible(editable) || unsafe.test(hint(editable)) ||
                !editable.contains(selection.anchorNode) || !editable.contains(selection.focusNode))) return {error:blocked};
            value=selection.toString();
            if (action==='put') {
                if (!editable) return {error:'Изменять можно только выделение в поле ввода.'};
                if (!value || value!==arg.before || !arg.after) return {error:changed};
                if (!document.execCommand('insertText',false,arg.after)) return {error:'Редактор отклонил изменение. Используйте «Копировать».'};
                return {written:true};
            }
        }
        if (!value || value.length>16000 || !ordinary(value)) return {error:'Выберите обычный текст до 16 000 символов.'};
        return {value};
    }
    const inputs = Array.from(document.querySelectorAll('input,textarea')).slice(0,300);
    if (action === 'check') {
        const fields=inputs.filter(el=>safe(el,true));
        const invalid=fields.filter(el=>!el.validity.valid).map(el=>
            description(el)+' · '+(el.validity.valueMissing?'нужно заполнить':el.validity.tooShort?'слишком коротко':'проверьте формат'));
        return {total:fields.length, invalid:invalid.slice(0,12)};
    }
    if (action === 'fill') {
        const names = {'given-name':'given','family-name':'family','address-level2':'city','email':'mail'};
        const done=[];
        for (const el of inputs) {
            if (!safe(el,true) || el.value || !el.isConnected) continue;
            const field = el.autocomplete.split(' ').pop().toLowerCase();
            let key = Object.hasOwn(names,field) ? names[field] : null;
            if (!key) {
                const label=description(el).replace(/[*:]$/,'').trim();
                if (/^(имя|first.?name|given.?name)$/i.test(label)) key='given';
                if (/^(фамилия|surname|family.?name|last.?name)$/i.test(label)) key='family';
                if (/^(город|city|town)$/i.test(label)) key='city';
                if (/^(почта|e-?mail|электронная почта)$/i.test(label)) key='mail';
            }
            if (key && !done.includes(key) && typeof arg[key]==='string' && arg[key] && set(el,arg[key])) done.push(key);
        }
        return {count:done.length};
    }
    if (action === 'preserve' || action === 'recover') {
        const items=[];
        let count=0, size=0;
        for (const el of inputs) {
            if (!el.isConnected || !safe(el) || (!el.id && !el.name)) continue;
            const key=[el.tagName,el.type,el.form?.id,el.id,el.name,description(el)].join('|');
            if (key.length>220) continue;
            if (action==='preserve' && el.value && ordinary(el.value) && el.value.length<=4000) {
                if (items.length>=40 || (size+=el.value.length)>24000) return {error:'Форма слишком большая для черновика.'};
                items.push({key,value:el.value});
            } else if (action==='recover' && !el.value) {
                const entry = arg.filter(item=>item.key===key);
                if (entry.length===1 && set(el,entry[0].value)) count++;
            }
        }
        if (action==='preserve' && !items.length) return {error:'Нет заполненных обычных полей для сохранения.'};
        return action==='preserve'? {items} : {count};
    }
    return {error:'Неизвестное действие.'};
}
