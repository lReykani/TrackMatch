'use strict';

const artistKey = name => name.normalize('NFD').toLowerCase()
  .replace(/\b(?:feat(?:uring)?|ft)\.?\s+.*$/i,'').replace(/[^\p{L}\p{N}]+/gu,'');
const translit = {а:'a',б:'b',в:'v',г:'g',д:'d',е:'e',ж:'zh',з:'z',и:'i',к:'k',л:'l',м:'m',н:'n',о:'o',п:'p',р:'r',с:'s',т:'t',у:'u',ф:'f',х:'kh',ц:'ts',ч:'ch',ш:'sh',щ:'shch',ъ:'',ы:'y',ь:'',э:'e',ю:'yu',я:'ya'};
const roman = key => key.replace(/[а-я]/g,c=>translit[c]??c);
const consonants = key => key.replace(/[aeiouy]/g,'').replace(/(.)\1+/g,'$1');

// Loose matches are suggestions only. A user always chooses the actual credited name.
function oneEdit(a,b){
  if(Math.abs(a.length-b.length)>1)return false;
  if(a.length<b.length)[a,b]=[b,a];
  for(let i=0;i<b.length;i++)if(a[i]!==b[i])return a.slice(i+1)===b.slice(i+(a.length===b.length?1:0));
  return true;
}
function artistEntry(name,count=0){
  const key=artistKey(name),latin=roman(key);
  return {name,key,latin,short:consonants(latin),count};
}
function artistIndex(songs) {
  const entries=new Map();
  for(const song of songs){
    if(song.unidentified)continue;
    const seen=new Set();
    for(const name of [song.artist,...(song.info?.guests||[])]){
      const key=artistKey(name);
      if(!key||seen.has(key))continue;
      seen.add(key);
      if(!entries.has(key))entries.set(key,artistEntry(name));
      entries.get(key).count++;
    }
  }
  return {entries,ordered:[...entries.values()].sort((a,b)=>b.count-a.count || a.name.localeCompare(b.name,'ru'))};
}
function matchArtists(index,text){
  const q=artistEntry(text);
  if(!q.key)return index.ordered;
  const buckets=[[],[],[],[],[],[]];
  for(const a of index.ordered){
    const rank=a.key===q.key?0:a.key.startsWith(q.key)?1:a.key.includes(q.key)?2:
      a.latin.includes(q.latin)?3:q.short.length>=3&&a.short.includes(q.short)?4:
      q.short.length>=5&&oneEdit(a.short,q.short)?5:-1;
    if(rank>=0)buckets[rank].push(a);
  }
  return buckets.flat();
}

function matchArtistList(index,text,max){
  // A comma can be part of a stage name. Prefer a complete local match.
  if(!/[,;\n]/.test(text)||index.entries.has(artistKey(text)))return null;
  const parts=text.split(/[;\n]/.test(text)?/[;\n]/:',').map(x=>x.trim()).filter(Boolean);
  if(parts.length<2)return null;
  const list=new Map();
  for(const name of new Set(parts)){
    const exact=index.entries.get(artistKey(name));
    const matches=exact?[exact]:matchArtists(index,name);
    if(matches.length!==1)return null;
    list.set(matches[0].key,matches[0]);
    if(list.size>max)break; // Keep the extra match so the picker can explain the limit.
  }
  return list.size>1?[...list.values()]:null;
}

let cachedArtists=null;
const artistModes={
  blend:['Смешанный','Выбери одного исполнителя для поиска похожей музыки или несколько для общей подборки.'],
  intersection:['Пересечение','Ищем общие песни, исполнителей и сходства в звучании выбранных артистов.'],
  discovery:['Открытия','Исполнители вне твоей медиатеки. Выше поднимаются артисты с небольшой аудиторией в Deezer.'],
  catalog:['Песни артистов','Ищем недостающие песни выбранных артистов, включая совместные записи. Для редких релизов включи глубокий поиск.']
};
function artistPicker() {
  const d=draft, max=state.artistLimit;
  const index=cachedArtists??=artistIndex(state.songs);
  const selected=new Map(d.artists.map(n=>[artistKey(n),n]));
  const weights=new Map(d.artists.map((n,i)=>[artistKey(n),d.weights[i]??50]));
  dialog('По исполнителям',`
    <div class="artist-types">${Object.entries(artistModes).map(([k,[text]])=>`<button data-strategy="${k}">${text}</button>`).join('')}</div>
    <p class="artist-intro" id="strategyHint" aria-live="polite"></p>
    <div class="artist-search">
      <label class="search">${icon('search',18)}<input id="artistQuery" type="search" maxlength="${(400+2)*max}" autocomplete="off" aria-label="Имя исполнителя" placeholder="Имя или несколько через запятую"></label>
      ${action('lookupArtist',icon('search',16)+'Найти в каталоге','button secondary','disabled')}
    </div>
    <div class="artist-selected"><span id="artistCount" aria-live="polite"></span>${action('weights',icon('sliders',14)+'Влияние','link')}${action('clearArtists','Очистить','link')}</div>
    <div id="artistChips"></div>
    <section id="weights" hidden></section>
    <div id="artistStatus" role="status"></div><section id="artistList" aria-label="Исполнители"></section>
    <div class="artist-filters">
      <label class="line"><span>Скрыть треки из моей медиатеки</span><input id="hideLibrary" class="switch" type="checkbox"></label>
      <small id="libraryHint"></small>
      <div class="line"><label for="count">Треков в подборке</label>${countSelect(d)}</div>
    </div>
    ${discoveryControls(d)}
    <details class="artist-more"><summary>Язык, разнообразие и повторы</summary>${searchControls(d,false)}</details>`,
    action('allModes',icon('sliders',16)+'Все режимы','link')+savePresetButton()+
    action('applyOptions','Применить','button secondary')+
    action('applyFind',icon('sparkle',17)+'Подобрать треки','button primary'),'artist-dialog');

  const input=$('#artistQuery'),chips=$('#artistChips'),rows=$('#artistList'),status=$('#artistStatus');
  const lookup=$('[data-action=lookupArtist]',modal),clear=$('[data-action=clearArtists]',modal),hide=$('#hideLibrary');
  let remote=null,request=0,items=[],shown=40,batch=null,exact=null;
  const submit=$$('[data-action=applyOptions],[data-action=applyFind],[data-action=savePreset]',modal);
  // A full name from the visible suggestions can be submitted directly.
  // Partial matches and lists still require an explicit selection.
  for(const button of submit)button.onclick=()=>{if(exact)toggle(exact);};
  const weightBox=$('#weights'),weightToggle=$('[data-action=weights]',modal);
  function paintShares(){
    const total=d.weights.reduce((sum,x)=>sum+x,0);
    $$('output',weightBox).forEach((out,i)=>out.textContent=(100*d.weights[i]/total).toLocaleString('ru-RU',{maximumFractionDigits:1})+'%');
  }
  function drawWeights(){
    weightToggle.hidden=selected.size<2;
    if(weightToggle.hidden)weightBox.hidden=true;
    weightToggle.setAttribute('aria-expanded',String(!weightBox.hidden));
    if(weightBox.hidden)return;
    weightBox.innerHTML=`<div class="weight-note"><small>Вес от 1 до 100. Доля пересчитывается автоматически.</small>${action('equal','Поровну','link')}</div>`+
      d.artists.map((artist,i)=>`<label><span title="${esc(artist)}">${esc(artist)}</span><input type="range" data-weight="${i}" min="1" max="100" value="${d.weights[i]}" style="--pos:${d.weights[i]}%"><output></output></label>`).join('');
    paintShares();
  }
  weightToggle.onclick=()=>{weightBox.hidden=!weightBox.hidden;drawWeights();};
  weightBox.oninput=e=>{
    const el=e.target,i=+el.dataset.weight;
    d.weights[i]=+el.value;weights.set(artistKey(d.artists[i]),+el.value);
    paintRange(el);paintShares();
  };
  weightBox.onclick=e=>{
    if(e.target.closest('[data-action=equal]')){weights.clear();d.weights.fill(50);drawWeights();}
  };
  const syncFilter=()=>{
    const only=d.artistMode==='catalog',discover=d.artistMode==='discovery';
    $('#newArtists').disabled=only||discover;
    $('#newArtists').checked=discover||!only&&d.newArtists;
    hide.disabled=only||discover||d.newArtists;
    hide.checked=hide.disabled||d.hideLibrary;
    $('#libraryHint').textContent=only?'В этом режиме ищем только недостающие песни.':discover||d.newArtists?'Включён фильтр «Только новые исполнители».':
      hide.checked?'Новые песни знакомых исполнителей могут попасть в подборку.':
      'Знакомые песни могут вернуться. Оценённые треки останутся скрытыми.';
  };
  syncFilter();
  hide.onchange=()=>{d.hideLibrary=hide.checked;syncFilter();};
  $('#newArtists').onchange=e=>{d.newArtists=e.target.checked;syncFilter();};
  const setStrategy=()=>{
    const count=selected.size||(exact?1:0);
    let hint=artistModes[d.artistMode][1];
    if(d.artistMode==='intersection'&&count<2)
      hint='По одному исполнителю найдём похожие треки. Добавишь второго — поищем общее.';
    if(d.artistMode==='blend'&&count===1)hint='Подберём похожие треки по одному исполнителю.';
    if(d.artistMode==='blend'&&count>1)hint='Общая подборка. Влияние каждого исполнителя можно настроить ниже.';
    $('#strategyHint').textContent=hint;
    for(const b of $$('[data-strategy]',modal))b.setAttribute('aria-pressed',String(d.artistMode===b.dataset.strategy));
    syncFilter();
    for(const el of submit)el.disabled=!count;
  };
  for(const b of $$('[data-strategy]',modal))b.onclick=()=>{d.artistMode=b.dataset.strategy;setStrategy();};
  function update(){
    const addedArtist=selected.size>d.artists.length;
    const changed=addedArtist||selected.size!==d.artists.length;
    d.artists=[...selected.values()];
    d.weights=d.artists.map(n=>weights.get(artistKey(n))??50);
    $('#artistCount').textContent=`Выбрано: ${selected.size} из ${max}`;
    clear.hidden=!selected.size;
    if(changed||weightBox.hidden)drawWeights();
    chips.innerHTML=d.artists.map(n=>`<button data-remove="${esc(artistKey(n))}" aria-label="Убрать ${esc(n)}" title="${esc(n)}"><span>${esc(n)}</span>${icon('x',14)}</button>`).join('');
    if(addedArtist)chips.scrollTop=chips.scrollHeight;
    const text=input.value.trim();
    batch=matchArtistList(index,text,max);
    lookup.innerHTML=batch?icon('plus',16)+'Добавить всех':icon('search',16)+'Найти в каталоге';
    lookup.disabled=!artistKey(text)||(batch?new Set([...selected.keys(),...batch.map(a=>a.key)]).size>max:text.length>120);
    items=batch??remote??matchArtists(index,text);
    const typed=text.toLowerCase();
    exact=!selected.size&&!batch&&typed?items.slice(0,shown).find(a=>a.name.toLowerCase()===typed):null;
    setStrategy();
    status.textContent=remote?'Результаты из каталога':items.length?'В медиатеке · '+fmt(items.length):
      text?'В медиатеке совпадений нет. Нажми «Найти в каталоге».':
      selected.size?'Можно подобрать треки или добавить ещё исполнителя.':'Введи имя и нажми «Найти в каталоге». Импорт не обязателен.';
    if(exact)status.textContent='Точное совпадение. Можно сразу нажать «Подобрать треки».';
    if(remote && !items.length)status.textContent='Совпадений нет. Попробуй оригинальное написание имени.';
    if(batch)status.textContent=lookup.disabled?`Можно выбрать до ${max} исполнителей.`:`Найдено в медиатеке: ${batch.length}. Проверь имена и добавь всех сразу.`;
    else if(text.length>120)status.textContent='Для поиска в каталоге введи одно имя до 120 символов.';
    if(selected.size===max)status.textContent=`Выбрано ${max} исполнителей. Убери одного, чтобы добавить другого.`;
    rows.innerHTML=items.slice(0,shown).map((a,i)=>{
      const added=selected.has(a.key);
      const initials=a.name.split(/\s+/).slice(0,2).map(w=>Array.from(w)[0]).join('').toUpperCase();
      return `<button class="artist-item" data-pick="${i}" aria-pressed="${added}" ${!added&&selected.size>=max?'disabled':''}>
        <span class="artist-avatar tile-${a.key.codePointAt(0)%5}">${esc(initials)}</span>
        <strong title="${esc(a.name)}">${esc(a.name)}</strong><small>${a.count?amount(a.count):'Каталог'}</small>${icon(added?'check':'plus',17)}</button>`;
    }).join('')+(items.length>shown?action('moreArtists','Показать ещё','link'):'');
    rows.hidden=!items.length;
  }
  function restart(){
    ++request;remote=null;shown=40;rows.scrollTop=0;update();
  }
  input.oninput=restart;
  input.onpaste=e=>{
    const text=e.clipboardData?.getData('text/plain')||'';
    if(!text.includes('\n')||text.length>input.maxLength||!matchArtistList(index,text,max))return;
    e.preventDefault();input.value=text.trim().replace(/[\r\n]+/g,'; ');restart();
  };
  function toggle(a){
    if(selected.has(a.key))selected.delete(a.key);
    else if(selected.size<max)selected.set(a.key,a.name);
    if(input.value){input.value='';restart();}else update();
    input.focus({preventScroll:true});
  }
  clear.onclick=()=>{selected.clear();weights.clear();restart();input.focus();};
  chips.onclick=e=>{
    const b=e.target.closest('[data-remove]');
    if(b){selected.delete(b.dataset.remove);restart();input.focus({preventScroll:true});}
  };
  rows.onclick=e=>{
    const b=e.target.closest('button');
    if(b?.dataset.pick!==undefined)toggle(items[+b.dataset.pick]);
    else if(b?.dataset.action==='moreArtists'){shown+=40;update();}
  };
  lookup.onclick=async()=>{
    if(batch){
      for(const a of batch)selected.set(a.key,a.name);
      input.value='';restart();input.focus({preventScroll:true});return;
    }
    const ticket=++request;
    lookup.disabled=true;status.textContent='Ищу в каталоге…';
    try{
      const names=await api('searchArtists',{query:input.value.trim()});
      if(ticket!==request||!input.isConnected)return;
      remote=names.map(n=>index.entries.get(artistKey(n))??artistEntry(n));
      rows.scrollTop=0;update();
    }catch(e){
      if(ticket!==request||!input.isConnected)return;
      status.textContent=e.message;lookup.disabled=false;
    }
  };
  input.onkeydown=e=>{
    if(e.key==='ArrowDown'){e.preventDefault();$('button:not(:disabled)',rows)?.focus();}
    if(e.key!=='Enter'||e.isComposing)return;
    e.preventDefault();
    if(batch)lookup.click();
    else if(items.length&&input.value.trim()&&!selected.has(items[0].key))toggle(items[0]);
    else if(!items.length)lookup.click();
  };
  update();input.focus({preventScroll:true});
}
