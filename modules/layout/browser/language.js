'use strict';
function swap(input) {
    const en = "qwertyuiop[]asdfghjkl;'zxcvbnm,." + String.fromCharCode(96) +
        'QWERTYUIOP{}ASDFGHJKL:"ZXCVBNM<>~@#$^&/?';
    const ru = 'йцукенгшщзхъфывапролджэячсмитьбюёЙЦУКЕНГШЩЗХЪФЫВАПРОЛДЖЭЯЧСМИТЬБЮЁ"№;:?.,';
    const [left,right] = /[а-яё]/i.test(input) ? [ru,en] : [en,ru];
    return Array.from(input, c => right[left.indexOf(c)] ?? c).join('');
}
function polite(text) {
    return text.replace(/(!){2,}/g,'.').replace(/\?{2,}/g,'?')
        .replace(/ну сколько можно[!? .]*/gi,'Подскажите, когда получится решить вопрос? ')
        .replace(/(?:немедленно|срочно)[ ,]*/gi,'по возможности сегодня ')
        .replace(/(?:это )?(?:полный |какой-то )?(?:бред|ужас|отстой|кошмар)/gi,'мне это не подходит')
        .replace(/(?:ты|вы) (?:не понял[аи]?|ошиб(?:ся|лась|лись))/gi,'кажется, мы по-разному это поняли')
        .replace(/(?<!\p{L})(?:сделай(?:те)?|пришли(?:те)?)(?!\p{L})(?!,? пожалуйста)/giu,
            word=>word+', пожалуйста,').replace(/[ \t]+/g,' ').trim();
}
function extract(text, reviews) {
    const sentences = Array.from(new Set(text.split(/(?<=[.!?])\s+|\n+/).map(s=>s.trim()).filter(s=>s.length>2))).slice(0,250);
    const words = s => s.toLowerCase().match(/[\p{L}]{4,}/gu) || [];
    const counts = new Map();
    for (const s of sentences)
        for (const w of new Set(words(s))) counts.set(w,(counts.get(w)||0)+1);
    const score = s => reviews
        ? words(s).reduce((n,w)=>n+Math.log(counts.get(w)),0)/Math.sqrt(s.length)
        : (s.includes('?')?3:0)+(/просим|надо|нужно|подтв|укаж|ответ|[а-я]йте|вышл|необход|please|must|send|confirm/i.test(s)?5:0) +
            (/\b\d{1,2}[:.]\d\d|завтра|сегодня|deadline|until/i.test(s)?3:0);
    const ordered=sentences.map((s,i)=>({s,i,rank:score(s)})).sort((a,b)=>b.rank-a.rank);
    const best=ordered.filter(x=>x.rank>0).slice(0,4);
    return (best.length?best:ordered.slice(0,3)).sort((a,b)=>a.i-b.i).map(x=>'• '+x.s).join('\n');
}
function meetingDate(text, now=new Date()) {
    const time=text.match(/(?:^|[^\d.])([01]?\d|2[0-3]):([0-5]\d)(?!\d)/);
    if(!time) throw new Error('Время не найдено. Выберите его вручную.');
    const date=new Date(now);
    const day=text.match(/\b([0-3]?\d)[./]([01]?\d)(?:[./](\d{4}))?\b/);
    if (day) {
        date.setFullYear(Number(day[3] || now.getFullYear()),Number(day[2])-1,Number(day[1]));
        if(date.getMonth()+1!==Number(day[2]) || date.getDate()!==Number(day[1])) throw new Error('Проверьте дату.');
    } else if (/завтра|tomorrow/i.test(text)) date.setDate(date.getDate()+(/послезавтра/i.test(text)?2:1));
    date.setHours(Number(time[1]),Number(time[2]),0,0);
    const local=new Date(+date-date.getTimezoneOffset()*60000);
    return local.toISOString().slice(0,16);
}
function appointment(when,title) {
    if (!when || !Number.isFinite(Date.parse(when))) throw new Error('Выберите дату и время.');
    const stamp=d=>d.toISOString().replaceAll(/[-:]/g,'').slice(0,15)+'Z';
    const subject=(title.trim()||'Встреча').replaceAll('\\','\\\\').replace(/\r?\n|\r/g,' ')
        .replace(/[;,]/g,c=>'\\'+c).slice(0,160);
    return ['BEGIN:VCALENDAR','VERSION:2.0','PRODID:-//sTools//Assistant//RU','BEGIN:VEVENT',
        'UID:'+crypto.randomUUID()+'@stools.local','DTSTAMP:'+stamp(new Date()),
        'DTSTART:'+stamp(new Date(when)),'DURATION:PT30M','SUMMARY:'+subject,'BEGIN:VALARM',
        'TRIGGER:-PT10M','ACTION:DISPLAY','DESCRIPTION:Встреча','END:VALARM','END:VEVENT','END:VCALENDAR',''].join('\r\n');
}
async function translate(input,sourceLanguage,targetLanguage,progress) {
    if (!globalThis.Translator) throw new Error('В этом браузере нет встроенного перевода. Обновите Chrome или Edge.');
    const opts={sourceLanguage,targetLanguage};
    if (await Translator.availability(opts)==='unavailable')
        throw new Error('Браузер не поддерживает эту языковую пару на устройстве.');
    const translator=await Translator.create({...opts,monitor(m) {
        m.addEventListener('downloadprogress',event=>{
            if(progress && Number.isFinite(event.loaded))
                progress(Math.max(0,Math.min(100,Math.round(event.loaded*100))));
        });
    }});
    try { return await translator.translate(input); }
    finally { translator.destroy(); }
}
async function brief(text,localModel) {
    if (localModel && globalThis.Summarizer) {
        const lang = /[а-яё]/i.test(text)?'ru':'en';
        const opts={type:'key-points',format:'plain-text',length:'short',outputLanguage:lang,expectedInputLanguages:[lang]};
        if (await Summarizer.availability(opts)!=='unavailable') {
            const model=await Summarizer.create(opts);
            try { return await model.summarize(text); }
            finally { model.destroy(); }
        }
    }
    return extract(text,true);
}
