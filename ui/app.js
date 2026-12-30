'use strict';
const $ = (query, parent=document) => parent.querySelector(query);
const $$ = (query, parent=document) => [...parent.querySelectorAll(query)];
const main = $('#main'), sidebar = $('#sidebar'), modal = $('#modal'), audio = $('#audio'), player = $('#player');
const esc = x => String(x ?? '').replace(/[&<>"']/g, c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const action = (a,txt,cls='',attr='') => `<button class="${cls}" data-action="${a}" ${attr}>${txt}</button>`;
const btn = (a,ico,tip,cls='',size=20) => action(a,icon(ico,size),'iconbtn '+cls,`title="${esc(tip)}" aria-label="${esc(tip)}"`);
const fmt = n=>n.toLocaleString('ru-RU');
const amount = n=>fmt(n)+' '+(n%100>=11&&n%100<=14?'треков':n%10===1?'трек':n%10>=2&&n%10<=4?'трека':'треков');
const dateFormat=new Intl.DateTimeFormat('ru-RU',{year:'numeric',month:'short',day:'numeric'});
const date = stamp => stamp?dateFormat.format(stamp*1000):'—';
const time = sec => !Number.isFinite(sec)?'0:00':`${Math.floor(sec/60)}:${String(Math.floor(sec%60)).padStart(2,'0')}`;
const modes = {all:'Вся медиатека',frequent:'Часто слушаю',recent:'Недавно добавлены',playlist:'Плейлист',manual:'Мой выбор',mix:'Свой микс',artists:'По исполнителям',likes:'По избранному'};
const needsLibrary=mode=>!['artists','similar','likes'].includes(mode);
const tabs = {home:['compass','Подборки'],library:['library','Медиатека'],likes:['heart','Избранное'],history:['history','История'],insights:['chart','Мой вкус'],settings:['settings','Настройки']};
const pending = new Map();
let sequence=0, toastTimer;
function api(action,data={},files=null) {
  return new Promise((resolve,reject)=>{
    const id=++sequence;
    pending.set(id,{resolve,reject});
    try {
      if(files)window.chrome.webview.postMessageWithAdditionalObjects({id,action,data},files);
      else window.chrome.webview.postMessage({id,action,data});
    }catch(e){pending.delete(id);reject(e);}
  });
}
window.chrome.webview.addEventListener('message',e=>{
  const {id,ok,reply,error,status}=e.data;
  if(status){const label=$('#status');if(label)label.textContent=status;return;}
  const task=pending.get(id);
  if(!task)return;
  pending.delete(id);
  ok?task.resolve(reply):task.reject(new Error(error));
});
function hideToast(){
  clearTimeout(toastTimer);
  $('#toast').classList.remove('shown');
  $('#toast').inert=true;
}
function toast(message,buttons='',avoid=null) {
  const box=$('#toast');
  clearTimeout(toastTimer);
  box.inert=false;
  box.innerHTML=buttons?`<span title="${esc(message)}">${esc(message)}</span>${buttons}`:esc(message);
  box.className=buttons?'shown with-actions':'shown';
  if(avoid&&avoid.getBoundingClientRect().bottom>box.getBoundingClientRect().top-20)box.classList.add('at-top');
  toastTimer=setTimeout(hideToast,buttons?7000:4100);
}
let state,options,page='home',draft,chosen=new Set(),list='',query='',order='smart',filter=0,libSort='default',limit=100;
let voteMap={},displayed=[],archived=null,viewed=null,busy=false,stagedText='',stagedName='',listsCache=[],listCounts=new Map();
const vote = t=>voteMap[t.key]||0;
const playlistNames=()=>listsCache;
const likes=()=>state.votes.filter(v=>v.value===1).map(v=>v.track);
const hasLikes=()=>state.votes.some(v=>v.value===1);
const likesHint='Нажми на сердце рядом с треком в подборке.';
const modeLabel=o=>o.mode==='similar'?'По одному треку':o.mode==='artists'?o.artists.length===1?o.artists[0]:`${artistModes[o.artistMode][0]} · ${o.artists.length}`:
  o.mode==='recent'?`Последние ${o.recent}`:o.mode==='playlist'?o.playlist||'Плейлист':modes[o.mode];
function init(result) {
  hideToast();
  state=result;
  cachedArtists=null;displayed=[];draft=null;stagedText='';stagedName='';libSort='default';
  listCounts=new Map();
  for(const t of state.songs)for(const label of Object.keys(t.lists)){
    const size=t.occurrences?.[label]?.length||1;
    listCounts.set(label,(listCounts.get(label)||0)+size);
  }
  listsCache=[...listCounts.keys()].sort((a,b)=>a.localeCompare(b,'ru'));
  options=structuredClone(state.settings);
  if(!state.songs.length&&needsLibrary(options.mode)&&hasLikes())options.mode='likes';
  chosen=new Set(options.selected);
  voteMap=Object.fromEntries(state.votes.map(v=>[v.track.key,v.value]));
  page='home';list='';query='';archived=null;order='smart';filter=0;limit=100;
  stopPlayer();
  render();
}
function tab(id) {
  const [ico,title]=tabs[id];
  const active=page===id && !(id==='library' && list);
  const badge=id==='settings'?updateBadge():id==='likes'&&likes().length?`<small>${likes().length}</small>`:'';
  return `<button class="nav ${active?'active':''}" data-page="${id}">${icon(ico,21)}${title}${badge}</button>`;
}
function drawSidebar() {
  const lists=playlistNames();
  sidebar.innerHTML=`<button class="brand" data-page="home"><img src="app.ico" alt="">Track<span>Match</span></button>
    <nav>${['home','library','likes','history','insights'].map(tab).join('')}${action('presets',icon('bookmark',21)+'Пресеты'+(state.presets.length?`<small>${state.presets.length}</small>`:''),'nav')}</nav>
    <section class="playlists"><div class="overline">Плейлисты ${btn('import','plus','Добавить плейлист','',18)}</div>
    <div class="scroll">${lists.map((x,i)=>`<button class="playlist ${list===x&&page==='library'?'selected':''}" data-list="${esc(x)}" title="${esc(x)} · ${amount(listCounts.get(x))}"><span class="tile tile-${i%5}">${icon('note',16)}</span><span class="list-label">${esc(x)}</span><small>${fmt(listCounts.get(x))}</small></button>`).join('')||'<span class="hint">Добавь первый плейлист</span>'}</div></section>
    <div class="side-foot">${action('guide',icon('book',21)+'Мини-гайд','nav guide-nav')}${tab('settings')}<div class="profile ${state.demo?'demo':''}"><span class="avatar">${icon(state.demo?'disc':'user',23)}</span><div><strong>${state.demo?'Демо-режим':'Моя музыка'}</strong><span>${amount(state.songs.length)}</span></div>${btn('dataInfo','info','О данных','',16)}</div></div>`;
}
function header(title,extra='') {
  return `<header><h1>${esc(title)}</h1><div class="actions">${extra}${action('import',icon('upload',17)+'Импорт музыки','button secondary')}</div></header>`;
}
const artistShortcut=()=>action('artists',icon('artists',19)+'По исполнителям','button artist-shortcut');
function welcome(){
  return `<header><h1>Подборки</h1><div class="actions">${action('guide',icon('book',17)+'С чего начать?','button secondary')}${action('dataInfo',icon('info',16)+'О данных','link')}</div></header>
  <section class="hero welcome">
    <div class="art"><div class="record"></div></div>
    <div class="hero-content"><div class="eyebrow">${icon('waves',18)} ПЕРВАЯ ПОДБОРКА</div>
    <h2>Найди похожую музыку</h2>
    <p>Выбери любимых исполнителей или добавь плейлист из Spotify. TrackMatch подберёт похожие песни.</p>
    <div class="actions">${action('artists',icon('artists',19)+'По исполнителям','button primary')}${action('import',icon('upload',17)+'Импорт музыки','button glass')}</div></div>
  </section>
  <section class="results start-options"><h2>Как добавить треки</h2>
    ${importChoice('clipboard','spotify','Вставить из Spotify','Выдели треки, нажми Ctrl+C, затем Ctrl+V здесь')}
    ${importChoice('choose','file','Выбрать файлы','Можно перетащить CSV, ZIP, JSON, TXT или TSV в окно')}
    ${importChoice('paste','list','Вставить текст или таблицу','По одной песне на строку: исполнитель — название')}
    <div class="import-links">${action('historyHelp','Как добавить историю прослушиваний?','link')}${action('exportHelp','Как получить CSV из Exportify?','link')}</div>
  </section>`;
}
function hero() {
  const demo=state.demo,favorites=options.mode==='likes';
  const artists=options.mode==='artists',ref=options.mode==='similar'?options.reference:null;
  const count=favorites?likes().length:state.songs.length,noLikes=favorites&&!count;
  const label=favorites||artists?modes[options.mode]:ref?'По одному треку':demo?'Демо-подборка':'Персональный поиск';
  const title=noLikes?'В избранном пока пусто':artists&&options.artistMode==='catalog'?'Песни вне медиатеки':
    artists||ref||favorites?'Похожие треки':'Твой музыкальный радар';
  const subtitle=noLikes?likesHint:favorites?`В избранном: ${amount(count)}`:ref?ref.artist+' — '+ref.title:
    artists?options.artists.join(' · '):demo?'Скопируй треки в Spotify и нажми Ctrl+V здесь.':`Ищем новую музыку по твоей коллекции · ${amount(count)}`;
  return `<section class="hero">
    <div class="art"><div class="record"></div></div>
    <div class="hero-content"><div class="eyebrow">${icon(favorites?'heart':'waves',18)} ${label}</div>
    <h2>${title}</h2><p>${esc(subtitle)}</p>
    <div class="actions">${action('find',icon('sparkle',19)+'Подобрать треки','button primary',noLikes?'disabled':'')}${action('options',icon('sliders',18)+`<span>${esc(modeLabel(options))}</span>`+icon('down',16),'button glass',`title="Основа поиска: ${esc(modeLabel(options))}"`)}</div></div>
  </section>`;
}
function sortControl(){
  const tracks=page==='likes'?likes():(archived||state.current)?.tracks||[];
  const canPredict=order==='chance'||tracks.some(t=>t.probability!=null);
  const additional=[['release','Новые релизы'],['fans','Меньше подписчиков'],['audio','По темпу']].map(([key,title])=>
    order===key||tracks.some(t=>t[key]!=null)?`<option value="${key}">${title}</option>`:'').join('');
  return `<label class="sort">${icon('sort',18)}<select id="sort" aria-label="Сортировка"><option value="smart">${page==='likes'?'Сначала новые':'Для тебя'}</option><option value="match">По совпадению</option>${canPredict?'<option value="chance">По шансу лайка</option>':''}${additional}<option value="artist">По исполнителю</option><option value="name">По названию</option></select>${icon('down',14)}</label>`;
}
function recoSection(title) {
  return `<section class="results"><div class="section-head"><h2>${esc(title)}</h2><span class="counter" id="total"></span>
    <div class="actions end">${sortControl()}${btn('filter','sliders','Фильтр совпадений','outline '+(filter?'on':''),18)}${btn('export','download','Сохранить список CSV','outline',18)}${btn('spotifyExport','spotify','Создать плейлист в Spotify','outline send-spotify',20)}</div></div>
    <div id="summary"></div><div id="rows"></div></section>`;
}
function empty(title,info,control='') {
  return `<div class="empty"><div class="empty-icon">${icon('waves',28)}</div><h3>${esc(title)}</h3><p>${esc(info)}</p>${control}</div>`;
}
function cover(t) {
  return `<span class="cover">${icon('note',19)}${t.cover?`<img src="${esc(t.cover)}" loading="lazy" alt="">`:''}</span>`;
}
function previewButton(t){
  const label=esc('Слушать фрагмент: '+t.artist+' — '+t.title);
  return `<button class="cover-btn" data-action="play" title="${label}" aria-label="${label}">${cover(t)}<span class="overplay">${icon('play',16)}</span></button>`;
}
const colors=score=>score>=90?'mint':score>=80?'aqua':score>=70?'lilac':'gold';
function meter(t){
  return `<button class="meter ${colors(t.score)}" data-action="details" title="Почему этот трек?">
    <span class="bar"><span style="width:${t.score}%"></span></span><b>${t.score}%</b>${t.probability!=null?`<small class="${t.probability>=75?'mint':t.probability>=50?'aqua':t.probability>=25?'lilac':'gold'}">Лайк ≈ ${t.probability}%</small>`:''}</button>`;
}
function name(t) {
  return `<span class="name"><strong title="${esc(t.title)}">${esc(t.title)}</strong><small title="${esc(t.artist)}">${esc(t.artist)}${t.inLibrary?'<span class="owned"> · В медиатеке</span>':''}</small></span>`;
}
function heart(t) {return btn('like','heart',vote(t)===1?'Убрать из избранного':'Нравится',vote(t)===1?'liked':'',20);}
function spotify(t){return btn('spotify','spotify',t.spotify?'Открыть в Spotify':'Найти в Spotify','spotify',21);}
function recoRows(change=null) {
  const current=archived||state.current;
  const host=$('#rows'),oldTop=host.getBoundingClientRect().top;
  const oldIndex=change?displayed.findIndex(t=>t.key===change.from):-1;
  const loaded=page==='likes'?likes():current?.tracks||[];
  displayed=loaded.filter(t=>t.score>=filter);
  if(order==='match') displayed.sort((a,b)=>b.score-a.score);
  if(order==='chance') displayed.sort((a,b)=>(b.probability??-1)-(a.probability??-1)||b.score-a.score);
  if(order==='release') displayed.sort((a,b)=>(b.release||'').localeCompare(a.release||''));
  if(order==='fans') displayed.sort((a,b)=>(a.fans??Infinity)-(b.fans??Infinity));
  if(order==='audio') displayed.sort((a,b)=>(a.audio?.tempo??Infinity)-(b.audio?.tempo??Infinity));
  if(order==='artist'||order==='name') {
    const prop=order==='name'?'title':'artist';displayed.sort((a,b)=>a[prop].localeCompare(b[prop],'ru'));
  }
  if(change)$('#sort').parentElement.outerHTML=sortControl();
  $('#sort').value=order;
  $('#total').textContent=displayed.length;
  let summary='';
  if(page==='home' && current && (current.time || current.notice)) {
    const stats=current.analysis;
    const text=stats?`${esc(current.label)} · Учтено: ${fmt(current.basis)} · Кириллица: ${stats.returned} из ${current.tracks.length}`:`${esc(current.label)} · Прошлый алгоритм: ${fmt(current.used)} из ${fmt(current.basis)}`;
    const count=priorTracks(current).length;
    const swaps=count?action('replacements',icon('history',15)+'Замены · '+count,'link','title="Посмотреть заменённые песни"'):'';
    summary=`<div class="meta"><span>${text}</span>${action('resultInfo',icon('info',15)+'Как подобрано','link')}${swaps}${current.notice?`<span>${esc(current.notice)}</span>`:''}</div>`;
  }
  $('#summary').innerHTML=summary;
  if(!displayed.length){
    $('#rows').innerHTML=filter?empty('Ничего не подошло','Уменьши минимальный процент совпадения.',action('resetFilter','Сбросить фильтр','button secondary')):
      options.mode==='likes'?empty('Здесь появятся рекомендации',hasLikes()?'Нажми «Подобрать треки», чтобы найти похожую музыку.':'Для первой подборки выбери другую основу поиска.',action('options',icon('sliders',18)+'Настроить подбор','button secondary')):
      options.mode==='artists'?empty('Исполнители выбраны','Нажми «Подобрать треки», чтобы найти похожую музыку.',action('artists','Изменить выбор','button secondary')):
      empty('Медиатека готова','Выбери основу поиска и нажми «Подобрать треки».',action('options',icon('sliders',18)+'Настроить подбор','button secondary'));
    updatePlayerRestore();return;
  }
  const byArtist=page==='home'&&current?.analysis?.artistSources?.length;
  const extraColumn={release:'Дата релиза',fans:'Подписчики Deezer',audio:'Темп'}[order];
  const rowMarkup=(t,i)=>{
    const tag=order==='release'?t.release?.split('-').reverse().join('.')||'—':
      order==='fans'?t.fans==null?'—':fmt(t.fans):order==='audio'?t.audio?Math.round(t.audio.tempo)+' BPM':'—':
      byArtist?(t.sharedBySound.length>1?t.sharedBySound:t.relatedArtists).join(', '):t.tags[0]||t.album||'—',v=vote(t);
    return `<div class="song-row grid ${v===-1||v===2?'dismissed':''}" data-idx="${i}">
      <button class="row-number" data-action="play" aria-label="Послушать ${esc(t.title)}"><span>${i+1}</span>${icon('play',16)}</button>
      <div class="identity">${previewButton(t)}
        ${action('details',name(t),'show-name')}</div>
      <span class="genre${byArtist?' source-artist':''}" title="${esc(tag)}">${esc(tag)}</span>
      ${meter(t)}
      <div class="row-actions">${heart(t)}${btn('dislike','dislike',v===-1?'Отменить оценку':'Не нравится',v===-1?'disliked':'',18)}${spotify(t)}${canReplace()?btn('replace','swap','Заменить только этот трек','',18):btn('details','dots','Подробнее', '',19)}</div>
    </div>`;
  };
  if(change&&$('.table-head',host)){
    // A current run fits on one page. Leave all other covers and controls mounted.
    const index=displayed.findIndex(t=>t.key===change.to);
    const size=$('.song-row',host).offsetHeight;
    if(oldIndex>=0)host.children[oldIndex+1].remove();
    if(index>=0){
      const html=rowMarkup(displayed[index],index);
      if(host.children[index+1])host.children[index+1].insertAdjacentHTML('beforebegin',html);
      else host.insertAdjacentHTML('beforeend',html);
    }
    $$('.song-row',host).forEach((row,i)=>{
      const shift=(+row.dataset.idx-i)*size;
      if(!shift)return;
      row.dataset.idx=i;
      $('.row-number span',row).textContent=i+1;
      if(!reduceMotion.matches)row.animate([{transform:`translateY(${shift}px)`},{transform:'none'}],
        {duration:280,easing:'cubic-bezier(.22,.8,.26,1)'});
    });
    if(main.scrollTop>0)main.scrollTop+=host.getBoundingClientRect().top-oldTop;
  }else{
    const rows=displayed.slice(0,limit).map(rowMarkup).join('');
    host.innerHTML=`<div class="grid table-head"><span>#</span><span>Трек</span><span class="genre">${extraColumn||(byArtist?'По исполнителю':'Жанр / альбом')}</span><button data-action="scoreInfo">Совпадение ${icon('info',14)}</button><span></span></div>${rows}${more()}`;
  }
  paintSwap();
  updatePlaying();
}
function more(){return displayed.length>limit?action('more','Показать ещё','button secondary more'):'';}
function library() {
  return header(list||'Медиатека')+`<div class="lib-toolbar"><label class="search">${icon('search',18)}<input id="query" type="search" placeholder="Найти трек или исполнителя" value="${esc(query)}"></label>
    <label class="sort">${icon('sort',18)}<select id="libSort"><option value="default">Порядок импорта</option><option value="plays">Чаще слушаю</option><option value="date">Новые сверху</option><option value="artist">Исполнитель</option></select>${icon('down',14)}</label>
    ${action('selectionSearch',icon('sparkle',18)+'<span id="selectionText"></span>','button primary')}</div>
    <div class="selection-summary"><span id="libSummary"></span><div class="actions">${action('deselect','Снять выделение','link')}${btn('spotifyExport','spotify','Создать плейлист из выбранных или всех найденных треков','send-spotify',19)}</div></div><div id="rows"></div>`;
}
let libraryStart=-1,libFrame=0,libRowHeight=0;
function refreshWindow(){
  if(page!=='library'||libFrame)return;
  libFrame=requestAnimationFrame(()=>{libFrame=0;drawLibraryWindow();});
}
main.addEventListener('scroll',refreshWindow,{passive:true});
new ResizeObserver(refreshWindow).observe(main);
function drawLibraryWindow(force=false){
  const host=$('#windowed');
  if(page!=='library'||!host)return;
  const height=parseFloat(getComputedStyle(host).getPropertyValue('--row-size'))||70;
  const top=main.getBoundingClientRect().top-host.getBoundingClientRect().top;
  const first=Math.max(0,Math.min(displayed.length-1,Math.floor(top/height)-10));
  const end=Math.min(displayed.length,first+Math.ceil(main.clientHeight/height)+24);
  if(!force&&height===libRowHeight&&first===libraryStart&&host.dataset.end===String(end))return;
  libRowHeight=height;libraryStart=first;host.dataset.end=end;
  host.style.height=(height*displayed.length)+'px';
  const rows=displayed.slice(first,end).map((t,n)=>{
    const i=first+n;
    return `<div class="song-row lib-grid" data-idx="${i}" style="top:${i*height}px">
      <input type="checkbox" aria-label="Выбрать ${esc(t.title)}" data-check="${i}" ${chosen.has(t.key)?'checked':''} ${t.unidentified?'disabled':''}>
      <div class="identity">${previewButton(t)}<button class="show-name" data-action="${t.unidentified?'play':'selectOne'}">${name(t)}</button></div>
      <span class="lib-cell">${date(t.entryDate??(list?t.lists[list]:t.added))}</span><span class="lib-cell">${!t.unidentified?btn('similar','sparkle','Больше похожих','lib-similar',16):''}${t.plays?fmt(t.plays):'—'}</span><div class="row-actions">${spotify(t)}</div></div>`;
  }).join('');
  host.innerHTML=rows;
  updatePlaying();
}
function librarySelection(){
  const unique=new Set(displayed.map(t=>t.key)).size;
  const repeats=displayed.length-unique;
  $('#libSummary').textContent=amount(displayed.length)+(repeats?` · Уникальных: ${fmt(unique)}`:'')+' · Выбрано: '+fmt(chosen.size);
  $('#selectionText').textContent=chosen.size?`По выбранным (${fmt(chosen.size)})`:list?'По плейлисту':'Настроить поиск';
  $('[data-action=deselect]').hidden=!chosen.size;
  const all=$('#selectAll');
  if(all){
    all.checked=displayed.every(t=>t.unidentified||chosen.has(t.key));
    all.indeterminate=!all.checked&&displayed.some(t=>chosen.has(t.key));
  }
  $$('[data-check]').forEach(el=>el.checked=chosen.has(displayed[+el.dataset.check].key));
}
function libraryRows(){
  $('#libSort').value=libSort;
  const normalized=query.toLocaleLowerCase().trim();
  displayed=state.songs.filter(t=>(!list||Object.hasOwn(t.lists,list))&&(!normalized||`${t.artist} ${t.title} ${t.album}`.toLocaleLowerCase().includes(normalized)));
  if(list)displayed=displayed.flatMap(t=>t.occurrences?.[list]?.map(p=>({...t,entryPos:p.position,entryDate:p.added}))||[t]);
  const added=t=>t.entryDate??(list?t.lists[list]:t.added);
  const position=t=>t.entryPos??t.positions[list]??0;
  if(libSort==='default'&&list)displayed.sort((a,b)=>position(a)-position(b));
  if(libSort==='date')displayed.sort((a,b)=>added(b)-added(a));
  if(libSort==='plays')displayed.sort((a,b)=>b.plays-a.plays);
  if(libSort==='artist')displayed.sort((a,b)=>a.artist.localeCompare(b.artist,'ru'));
  $('#rows').innerHTML=displayed.length?`<div class="lib-grid table-head"><input type="checkbox" aria-label="Выбрать все найденные" id="selectAll"><span>Трек</span><span>Добавлен</span><span>Прослушивания</span><span></span></div><div id="windowed"></div>`:empty('Треки не найдены','Попробуй изменить запрос.');
  main.scrollTop=0;librarySelection();drawLibraryWindow(true);
}
function historyPage(){
  return header('История')+(state.history.length?`<p class="intro">Последние подборки на этом компьютере</p><section>${state.history.map(run=>`<button class="run" data-run="${run.id}"><span class="tile">${icon('history')}</span><span class="name"><strong>${esc(run.label)}</strong><small>${date(run.time)} · ${new Date(run.time*1000).toLocaleTimeString('ru-RU',{hour:'2-digit',minute:'2-digit'})}</small></span><span>${amount(run.count)}</span>${icon('right',17)}</button>`).join('')}</section>`:
    empty('История пока пуста','Здесь будут последние 60 подборок.',action('home','К подборкам','button primary')));
}
function settingsPage() {
  return header('Настройки')+`<div class="settings-list">${updateSettings()}
    <section><h2>Поиск музыки</h2><p>Источник: ${esc(modeLabel(options))}. Количество рекомендаций: ${options.count}. Разнообразие: ${options.variety}%.</p>${action('options','Параметры подбора','button secondary')}</section>
    <section><h2>Оценки</h2><p>Нравится: ${likes().length} · Не нравится: ${state.votes.filter(v=>v.value===-1).length} · Уже знакомы: ${state.votes.filter(v=>v.value===2).length}. Лайки и дизлайки помогают выбрать похожие треки. «Уже знаю» только скрывает песню.</p><div class="actions">${action('scoreInfo','Как считаются проценты?','link')}${action('blocked','Скрытые треки','link')}</div></section>
    <section><h2>Чёрный список</h2><p>Исполнители из списка не попадут в новые рекомендации. Сейчас в списке: ${fmt(state.blockedArtists.length)}.</p>${action('blocklist','Управлять списком','button secondary')}</section>
    <section><h2>Мои отметки вокала</h2><p>Если в каталоге нет тега вокала, поиск может учесть твою отметку для исполнителя. Сохранено: ${fmt(state.voiceHints.length)}.</p>${action('voices','Указать вокал','button secondary')}</section>
    ${spotifySettings()}
    <section><h2>Личные данные</h2><p>Плейлисты, история прослушиваний и оценки хранятся локально в %LOCALAPPDATA%\\${esc(state.profile)}. При поиске названия и исполнители выбранных записей отправляются в музыкальные каталоги. Пароль от Spotify не нужен.</p><div class="actions">${action('dataInfo','Об источниках данных','link')}${action('clear',icon('trash',16)+'Удалить все данные','link danger')}</div></section>
    <p class="muted">${esc(state.appName)} ${esc(state.version)} · ListenBrainz, MusicBrainz, ReccoBeats, Cover Art Archive, Deezer, Apple Music, Spotify · ${action('license','Шрифт Onest','link')}</p></div>`;
}
function render(reset=false) {
  if(reset)main.scrollTop=0;
  updatePlayerRestore();
  drawSidebar();
  if(!state.songs.length && page==='library'){
    displayed=[];main.innerHTML=header('Медиатека')+empty('Медиатека пока пуста','Перетащи сюда файл с плейлистом или вставь список треков.',action('import',icon('plus',17)+'Добавить треки','button primary'));return;
  }
  if(page==='home') {
    if(!state.songs.length&&!state.current&&!archived&&(needsLibrary(options.mode)||options.mode==='likes'&&!hasLikes())){displayed=[];main.innerHTML=welcome();return;}
    main.innerHTML=header(archived?'Сохранённая подборка':'Подборки',archived?action('home','К текущей','button secondary'):artistShortcut())+
      (archived?'':hero()+searchShortcuts())+recoSection(archived?archived.label:'Рекомендации');
    recoRows();
  } else if(page==='likes'){
    if(!hasLikes()){
      displayed=[];filter=0;order='smart';
      main.innerHTML=header('Избранное')+empty('В избранном пока пусто',likesHint+' Тогда здесь можно будет подобрать похожую музыку.',action('home','К подборкам','button primary'));return;
    }
    main.innerHTML=header('Избранное',action('likesSearch',icon('sparkle',18)+'Подобрать по избранному','button primary'))+recoSection('Понравившиеся треки');
    recoRows();
  }
  else if(page==='library'){main.innerHTML=library();libraryRows();}
  else if(page==='history')main.innerHTML=historyPage();
  else if(page==='insights')main.innerHTML=insightsPage();
  else {main.innerHTML=settingsPage();paintUpdates();}
}
function go(next,playlist=''){
  if($('#toast').classList.contains('with-actions'))hideToast();
  closeDialog();page=next;list=playlist;query='';order='smart';filter=0;archived=null;limit=100;
  render(true);
}

function dialog(title,content,footer='',cls=''){
  modal.className=cls;
  modal.innerHTML=`<div class="dialog-header"><h2>${esc(title)}</h2>${busy?'':btn('close','x','Закрыть')}</div><div class="dialog-body">${content}</div>${footer?`<div class="dialog-footer">${footer}</div>`:''}`;
  if(!modal.open)modal.showModal();
  $('.dialog-body',modal).scrollTop=0;
}
function closeDialog(){ if(!busy){modal.close();modal.innerHTML='';viewed=null;linkDraft=null;} }
function loading(title,label){
  busy=true;
  dialog(title,`<div class="loading"><div class="spinner"></div><p id="status">${esc(label)}</p></div>`,action('cancel','Отменить','button secondary'));
}
function showError(e){
  busy=false;
  if(e.message==='Отменено'){closeDialog();toast('Отменено');return;}
  dialog('Не получилось',`<p>${esc(e.message)}</p>`,action('close','Понятно','button secondary'));
}
let linkDraft=null;
const importChoice=(a,ico,title,info)=>action(a,`<span class="tile">${icon(ico,21)}</span><span class="name"><strong>${title}</strong><small>${info}</small></span>${icon('right',18)}`,'choice');
function importDialog(error=''){
  linkDraft=null;
  dialog('Импорт музыки',`<section class="quick-import">
    <h3>${icon('spotify',24)} Из Spotify на компьютере</h3>
    <p>Открой плейлист или «Любимые треки». Кликни по строке песни, нажми <kbd>Ctrl+A</kbd> и <kbd>Ctrl+C</kbd>. Вернись сюда и вставь все треки сразу.</p>
    ${action('clipboard',icon('list',19)+'Вставить треки <kbd>Ctrl+V</kbd>','button primary')}
    <div class="error" id="linksError" role="alert">${esc(error)}</div>
    </section>
    ${importChoice('exportHelp','download','Вся коллекция через Exportify','Плейлисты и «Любимые треки» с датами добавления')}
    ${importChoice('choose','upload','Выбрать файлы','Можно перетащить CSV, ZIP, JSON, TXT или TSV в окно')}
    <div class="import-links">${action('paste','Вставить текст или таблицу','link')}${action('historyHelp','Как добавить прослушивания?','link')}</div>`, '', 'wide import-window');
}
function exportHelp(){
  dialog('Выгрузка через Exportify',`<p>Удобно для больших плейлистов, «Любимых треков» и поиска по точным датам добавления.</p>
    <ol class="steps"><li>Открой Exportify в браузере и нажми <b>Get Started</b>. Проверь разрешения на странице Spotify.</li>
    <li>Нажми <b>Export</b> рядом с плейлистом или <b>Liked Songs</b>. Кнопка <b>Export All</b> собирает все списки в ZIP.</li>
    <li>Перетащи скачанный CSV или ZIP в окно TrackMatch. Распаковывать архив не нужно.</li></ol>
    ${action('exportify','Открыть Exportify '+icon('outside',16),'button primary')}
    <p class="mini">Exportify — сторонний сервис. Для выгрузки ему нужно разрешить чтение медиатеки. TrackMatch не получает пароль или доступ к аккаунту Spotify.</p>`,action('import','Назад','button secondary')+action('choose',icon('upload',17)+'Выбрать CSV или ZIP','button secondary'));
}
function historyHelp(){
  dialog('История прослушиваний',`<p>Плейлисты можно импортировать сразу. В них нет числа прослушиваний. Для режима «Часто слушаю» подойдёт история Spotify или таблица с колонкой Play Count.</p>
    <p>В настройках конфиденциальности Spotify запроси данные аккаунта или расширенную историю. Подготовка может занять до 30 дней. Позже добавь ZIP — программа объединит историю с уже загруженными песнями.</p>
    ${action('privacy','Открыть настройки Spotify '+icon('outside',15),'link')}`,action('import','Назад','button secondary')+action('choose','Выбрать файлы','button primary'));
}
async function inspectLinks(text='',clipboard=false,label=''){
  if(busy)return;
  try{
    const result=await api('inspectLinks',{text,clipboard});
    let n=1;
    while(listsCache.includes('Spotify · '+n))n++;
    linkDraft={...result,label:label||'Spotify · '+n,order:'unsorted'};
    linkPreview();
  }catch(e){importDialog(e.message);}
}
function linkPreview(error=''){
  const d=linkDraft;
  dialog('Треки из Spotify',`<div class="link-count">${icon('spotify',24)}<strong>${amount(d.ids.length)}</strong>${d.duplicates?`<span>Повторов: ${d.duplicates}</span>`:''}${d.otherLinks?`<span>Прочих ссылок: ${d.otherLinks}</span>`:''}</div>
    <label class="field">Сохранить как плейлист<input id="linkLabel" maxlength="100" value="${esc(d.label)}"></label>
    ${selectField('linkOrder','Как отсортированы песни в Spotify?', [['unsorted','Обычный порядок'],['first','Новые сверху'],['last','Новые снизу']],d.order)}
    <p class="mini">Ссылки не содержат дат добавления. Для поиска по последним 50 или 100 трекам отсортируй список в Spotify по дате перед копированием.</p>
    <p class="mini">После подтверждения TrackMatch отправит только ID песен в ReccoBeats и MusicBrainz. Названия и исполнители в ReccoBeats получены из каталога Spotify. Если часть песен не найдётся, загрузи CSV через Exportify.</p>
    <div class="error">${esc(error)}</div>${error?action('exportHelp','Как получить CSV?','link'):''}`,action('import','Назад','button secondary')+action('importLinks',icon('download',17)+'Импортировать','button primary'));
}
async function importLinks(){
  const d=linkDraft;
  d.label=$('#linkLabel').value.trim()||d.label;d.order=$('#linkOrder').value;
  loading('Импорт из Spotify','Проверяю треки в медиатеке…');
  try{
    const result=await api('importLinks',{ids:d.ids,label:d.label});
    busy=false;closeDialog();init(result.state);main.scrollTop=0;
    options={...options,playlist:d.label,mode:'playlist',order:d.order==='unsorted'?'date':d.order};
    render();
    const r=result.report,missing=result.missing.length;
    const pickRecent=d.order!=='unsorted'&&r.matched>=50;
    dialog('Плейлист добавлен',`<div class="link-count">${icon('check',22)}<strong>${amount(r.matched)}</strong><span>Новых: ${r.added}</span></div>
      <p>«${esc(d.label)}» — основа следующего поиска. Порядок треков сохранён.</p>
      ${missing?`<div class="import-warning"><p>Не удалось распознать ${missing} из ${d.ids.length} ссылок. ${result.interrupted?'Один из каталогов не ответил. ':''}Для полного списка используй CSV.</p>${action('exportHelp','Как выгрузить через Exportify?','link')}</div>`:''}
      ${pickRecent?selectField('quickRecent','По каким трекам искать?',[[0,'Весь плейлист'],[50,'Последние 50'],...(r.matched>=100?[[100,'Последние 100']]:[])],0):''}`,
      action('openImported','К плейлисту','button secondary')+action('findImported',icon('sparkle',17)+'Подобрать треки','button primary'));
  }catch(e){busy=false;linkPreview(e.message==='Отменено'?'Импорт отменён. Список не изменён.':e.message);}
}
function looksLikeLinks(text){
  const first=text.trimStart().split(/[\r\n]/,1)[0];
  return /^(?:https?:\/\/(?:open\.spotify\.com|spotify\.link)\/|spotify:(?:track|playlist|album|episode):)/i.test(first)&&!/[\t;,].+[\t;,]/.test(first);
}
function pasteDialog(){
  dialog('Вставить список',`<label class="field">Название плейлиста<input id="listName" maxlength="100" value="${esc(stagedName||'Мой плейлист')}"></label><label class="field">Ссылки Spotify, таблица или текст<textarea id="pasted" rows="7" placeholder="Исполнитель — Название трека">${esc(stagedText)}</textarea></label>
    <p class="mini">Поддерживаются тире, дефис с пробелами и табуляция. Для поиска по последним добавлениям можно будет указать порядок строк.</p><div class="error" id="pasteError"></div>`,action('import','Назад','button secondary')+action('submitPaste','Импортировать','button primary'));
  $('#pasted').focus();
}
async function doImport(paste,files=null){
  if(paste){
    stagedText=$('#pasted').value.trim();stagedName=$('#listName').value.trim()||'Мой плейлист';
    if(!stagedText){$('#pasteError').textContent='Вставь хотя бы один трек.';return;}
    if(looksLikeLinks(stagedText)){await inspectLinks(stagedText,false,stagedName);return;}
  }
  loading('Импорт музыки','Готовлю медиатеку…');
  try{
    const result=await api(paste?'paste':files?'drop':'import',paste?{text:stagedText,label:stagedName}:{},files);
    busy=false;closeDialog();
    if(!result){importDialog();return;}
    stagedName='';stagedText='';
    init(result.state);
    main.scrollTop=0;
    const r=result.report;
    const summary=`${r.entries?`Строк: ${fmt(r.entries)} · `:''}Уникальных: ${fmt(r.matched)} · Новых: ${fmt(r.added)}${r.listens?' · Прослушиваний: '+fmt(r.listens):''}`;
    if(r.errors||r.incomplete)dialog('Результат импорта',`<p>${summary}</p>${r.incomplete?`<p>Без полных данных: ${fmt(r.incomplete)}. Эти записи видны в плейлисте и исключены из подбора.</p>`:''}${r.errors?`<p>Пропущено строк или файлов с ошибками: ${fmt(r.errors)}. Обработка остальных записей продолжилась.</p>`:''}`,action('close','Готово','button primary'));
    else toast(summary);
  }catch(e){
    if(paste&&e.message!=='Отменено'){busy=false;pasteDialog();$('#pasteError').textContent=e.message;}
    else showError(e);
  }
}
const option=(v,txt,sel)=>`<option value="${esc(v)}" ${v===sel?'selected':''}>${esc(txt)}</option>`;
const selectField=(id,caption,values,sel)=>`<label class="field">${caption}<select id="${id}">${values.map(([v,txt])=>option(v,txt,sel)).join('')}</select></label>`;
const range=(id,label,n)=>`<label class="range">${label}<output>${n}%</output><input type="range" id="${id}" min="0" max="100" value="${n}" style="--pos:${n}%"></label>`;
let gridMode;
function startDraft(preset){
  draft=structuredClone(preset||options);
  if(!preset||draft.mode!=='manual')draft.selected=[...chosen];
  gridMode=options.mode==='artists'?(!state.songs.length&&hasLikes()?'likes':'all'):options.mode;
}
function openOptions(mode,artist){
  startDraft();
  if(mode)draft.mode=mode;
  if(artist){draft.artists=[artist];draft.weights=[50];draft.artistMode='blend';}
  if(mode==='playlist')draft.playlist=list;
  drawOptions();
}
function drawOptions(){
  if(draft.mode==='artists'){artistPicker();return;}
  gridMode=draft.mode;
  const d=draft,lists=playlistNames(),icons=['library','waves','clock','list','check','sliders','artists','heart'];
  const recent=['recent','mix'].includes(d.mode),freq=['frequent','mix'].includes(d.mode);
  if(d.mode==='playlist'&&!lists.includes(d.playlist))d.playlist=lists[0]||'';
  let extra='';
  if(d.mode==='similar'&&d.reference)extra=`<div class="detail-title">${cover(d.reference)}${name(d.reference)}</div>`;
  if((recent||freq||d.mode==='playlist')&&lists.length)extra+=selectField('playlist','Источник',[...(d.mode==='playlist'?[]:[['','Все плейлисты и медиатека']]),...lists.map(x=>[x,x])],d.playlist);
  if(d.mode==='playlist'&&!lists.length)extra+='<p class="mini">Импортируй плейлист, чтобы включить этот режим.</p>';
  if(d.mode==='manual')extra+=action('pickSongs',`${icon('check',17)} Выбрать в медиатеке · ${d.selected.length}`,'button secondary');
  if(freq)extra+=selectField('period','Прослушивания',[[0,'Всё время'],[7,'За 7 дней'],[30,'За 30 дней'],[90,'За 90 дней'],[180,'За полгода'],[365,'За год']],d.period);
  if(recent)extra+=`<div class="field-pair">${selectField('recent','Последние добавления',[50,100,200].map(n=>[n,amount(n)]),d.recent)}${selectField('order','Порядок', [['date','По дате добавления'],['first','Новые в начале списка'],['last','Новые в конце списка']], d.order)}</div>`;
  if(d.mode==='mix')extra+=`<div class="mix">${d.mix.map((v,i)=>range('mix'+i,['Вся коллекция','Часто слушаю','Недавние'][i],v)).join('')}<small>Приоритеты считаются относительно друг друга. 0% исключает источник.</small></div>`;
  if(recent&&d.order==='date'){
    const n=state.songs.filter(t=>(d.playlist?t.lists[d.playlist]:t.added)>0).length;
    extra+=`<p class="mini">${n?`С датами добавления: ${amount(n)}.`:'В этом списке нет дат добавления. Укажи порядок строк.'} Даты прослушиваний не используются.</p>`;
  }
  if(freq&&!state.songs.some(t=>t.plays>0))extra+='<p class="mini">Нужна история прослушиваний Spotify или CSV с колонкой Play Count.</p>';
  const explain={all:'Все плейлисты, сохранённые и прослушанные треки.',frequent:'Учитываем повторы, разные дни и короткие пропуски.',recent:'Отбор по добавлению в коллекцию или в выбранный плейлист.',playlist:'Используем только песни из выбранного плейлиста.',manual:'Поиск по отмеченным трекам.',mix:'Настрой относительный вес каждого источника.',similar:'Ищем по одной песне. Саму запись пропустим.'};
  const liked=d.mode==='likes'?likes().length:0;
  if(d.mode==='likes'){
    explain.likes=liked?`<b>В избранном: ${amount(liked)}.</b> При каждом поиске берём треки с сердцем из текущего профиля. Исполнителей из чёрного списка пропускаем.`:
      `<b>В избранном пока пусто.</b> ${likesHint}`;
    extra='<p class="mini">Как и в других режимах, музыкальные каталоги получают названия и ID выбранных треков, а также имена исполнителей. Оценки остаются на компьютере.</p>';
  }
  dialog('Параметры подбора',`<div class="mode-grid">${Object.entries(modes).map(([m,label],i)=>`<button data-mode="${m}" aria-pressed="${m===d.mode}" class="mode ${m===d.mode?'chosen':''}">${icon(icons[i],18)}${label}</button>`).join('')}</div>
    <p class="mini" role="status">${explain[d.mode]}</p>${extra}<hr>${searchControls(d)}
    <p class="mini">Все выбранные песни влияют на профиль. Число запросов к каталогам видно в «Как подобрано».</p>`,
    savePresetButton()+action('applyOptions','Применить','button secondary')+action('applyFind',icon('sparkle',17)+'Подобрать','button primary'),'wide');
  if(d.mode==='likes'&&!liked)for(const b of $$('.dialog-footer button',modal))b.disabled=true;
}
function countSelect(d){
  return `<select id="count" aria-label="Треков в подборке">${[10,20,30,50,75,100].map(n=>option(n,n,d.count)).join('')}</select>`;
}
function searchControls(d,withCount=true){
  return `${withCount?discoveryControls(d):''}${selectField('russianShare','Русскоязычная музыка', [[-1,'Авто · как в выбранной музыке'],[100,'Только с кириллицей'],[75,'Около 75%'],[50,'Около 50%'],[25,'Около 25%'],[0,'Без кириллицы'],[-2,'Без ограничений']],d.russianShare??-1)}
    <p class="mini">Ориентир — кириллица в названии. Язык вокала может отличаться. В режиме «Авто» учитываются веса треков.</p>
    ${range('variety','Разнообразие',d.variety)}<div class="extent"><span>Ближе к знакомому</span><span>Больше открытий</span></div>
    ${withCount?`<div class="line"><span>Треков в подборке</span>${countSelect(d)}</div>`:''}
    <label class="line">Только новые исполнители<input id="newArtists" type="checkbox" class="switch" ${d.newArtists?'checked':''}></label>
    <label class="line">Исключить 10 прошлых подборок<input id="hidePrevious" type="checkbox" class="switch" ${d.hidePrevious?'checked':''} ${d.neverRepeat?'disabled':''}></label>
    <label class="line">Никогда не повторять<input id="neverRepeat" type="checkbox" class="switch" ${d.neverRepeat?'checked':''}></label>
    <small>Вся доступная история, включая заменённые треки. Включи для полного исключения повторов.</small>`;
}
// The active profile supplies the favorites at search time, including for presets.
const searchOptions=o=>o.mode==='likes'?{...o,selected:[],reference:null}:o;
async function find(){
  if(options.mode==='artists'&&!options.artists.length){openOptions('artists');return;}
  if(options.mode==='likes'&&!hasLikes()){openOptions('likes');return;}
  if(!state.songs.length&&needsLibrary(options.mode)){importDialog();return;}
  if(options.mode==='manual'&&!options.selected.length){openOptions('manual');return;}
  hideToast();
  loading('Ищу новую музыку','Подбираю исходные треки…');
  try{
    const request=searchOptions(options);
    const {result,history}=await api('find',request);
    state.current=result;state.history=history;state.settings=structuredClone(request);
    busy=false;go('home');
  }catch(e){
    if(options.mode!=='artists'||e.message==='Отменено'){showError(e);return;}
    busy=false;
    dialog('Не получилось подобрать треки',`<p>${esc(e.message)}</p>`,action('close','Закрыть','button secondary')+action('artists','Изменить выбор','button primary'));
  }
}
function resultInfo(){
  const r=archived||state.current,s=r.analysis;
  if(!s){
    dialog('Основа подбора',`<p>Подборка создана прошлой версией. Источник: ${esc(r.label)} · ${amount(r.basis)}. Для поиска использовано ${r.used}, нашлись связи для ${r.found}.</p><p>Запусти новый подбор, чтобы учесть весь список, характеристики записей и долю музыки с кириллицей.</p>`,action('options','Настроить новый поиск','button primary'));return;
  }
  const line=(k,v)=>`<div class="stat-line"><span>${k}</span><b>${v}</b></div>`;
  const artists=s.artistSources?`<p class="mini">После имени — доля влияния. Справа: в медиатеке / в рекомендациях по этому источнику. Совпадения по звучанию показаны отдельно в карточке трека.</p>
    ${s.artistSources.map(a=>line(esc(a.name)+(a.share?` · ${Math.round(a.share*1000)/10}%`:''),`${fmt(a.localTracks)} / ${fmt(a.recommendations)}`)).join('')}
    ${s.shared?line('Совпадений по нескольким источникам',fmt(s.shared)):''}
    ${line('Скрыто треков из медиатеки',s.hideLibrary?fmt(s.filteredLibrary):'Фильтр выключен')}<hr>`:'';
  dialog('Как подобрано',`<h3>${esc(r.label)}</h3>${artists}<p class="mini">Данные на момент поиска. ${s.artistSources?'Если песен исполнителя в медиатеке нет, для поиска берём доступные примеры из каталога.':'В основе учитываются уникальные треки с достаточными данными.'}</p>
    ${line('Учтено в музыкальном профиле',fmt(r.basis))}${line('С характеристиками звучания',fmt(s.withAudio))}${line('С жанрами',fmt(s.withGenres))}${line('Исполнителей, включая совместные записи',fmt(s.artists))}${line('Названий с кириллицей',fmt(s.cyrillic))}${line('Твоих оценок',fmt(s.ratings))}
    ${s.soundRatings!=null?line('Оценённых треков для сравнения звучания',fmt(s.soundRatings)):''}
    ${s.replacements?line('Заменено треков',fmt(s.replacements)):''}
    <hr><h3>${s.deep?'Глубокий поиск':'Поиск'} в каталогах</h3>
    ${s.filteredSound?line('Отсеяно по фильтрам',fmt(s.filteredSound))+line('Из них с неполными данными',fmt(s.missingData)):''}
    ${line('Треки со связями в ListenBrainz',`${r.found} из ${r.used}`)}${line('Исполнители с ответом каталога',`${s.artistMatches} из ${s.artistQueries}`)}
    ${s.filteredHistory!=null?line('Пропущено по истории',fmt(s.filteredHistory))+line('Оценены или скрыты',fmt(s.filteredRatings)):''}
    ${line('Кандидатов после первого отбора',fmt(r.pool))}
    ${s.expandedPool!=null?line('Из них найдено дополнительно',fmt(s.expandedPool)):''}
    ${s.expandedPool?'<p class="mini">Когда у отдельных песен мало связей, помогают радио Deezer и поиск по похожим исполнителям. Нажми на название трека в подборке, чтобы посмотреть его источник.</p>':''}
    ${line('Сравнено по звучанию',fmt(s.comparedAudio))}${line('В выдаче со сравнением по звучанию',`${s.finalAudio} из ${r.tracks.length}`)}${line('В выдаче с кириллицей',`${s.returned} из ${r.tracks.length}`)}
    <p class="mini">Для ${fmt(s.comparedAudio)} кандидатов с данными сравнили темп, энергию и ещё пять параметров с ${fmt(s.withAudio)} записями. Для остальных учитывались связи, исполнители, жанры и оценки. Кириллица в названии — приблизительный признак языка.</p>`,action('scoreInfo','О процентах','button secondary')+action('options','Настроить подбор','button primary'),'wide');
}
function scoreInfo(){
  dialog('Что означают проценты?',`<p>Совпадение показывает, насколько трек близок к основе подбора. Влияют совместные прослушивания, любимые исполнители, жанры, твои оценки и при наличии данных — сходство звучания.</p>
    <p>В порядке «Для тебя» учитываем, какое звучание ты отмечаешь сердцем или пальцем вниз и как часто тебе нравятся новые исполнители по сравнению со знакомыми. «Уже знаю» просто скрывает песню.</p>
    <div class="legend">${[['mint','90–99%','Очень близко'],['aqua','80–89%','Высокое совпадение'],['lilac','70–79%','Хорошее совпадение'],['gold','До 70%','Попробуй новое']].map(([c,p,t])=>`<div class="${c}"><b>${p}</b> ${t}</div>`).join('')}</div>
    <p>После 40 оценок в новых подборках появится прогноз «Лайк ≈ …%» для треков, рядом с которыми уже есть хотя бы 15 оценок (±7 пунктов). Он основан на доле твоих лайков с поправкой на среднее. Цвет прогноза меняется при 25%, 50% и 75%. Можно сортировать по шансу лайка.</p><p class="mini">Оценок сейчас: ${state.votes.filter(v=>Math.abs(v.value)===1).length}.</p>`);
}
function dataInfo(){
  dialog('О данных',`<p>${state.demo?'Сейчас открыт пример из 12 треков. Данные примера и оценки в нём отделены от твоей медиатеки. ':''}Архивы обрабатываются на компьютере. Из истории используются треки, время и длительность прослушивания. Подкасты, платёжная информация и записи с флагом приватной сессии пропускаются.</p>
    <p>TrackMatch проверяет выпуски на GitHub и загружает обновление по кнопке или при включённой автоустановке. GitHub видит IP-адрес. Медиатека, оценки и данные Spotify в запрос не входят. Перед установкой приложение проверяет подпись и контрольную сумму архива.</p>
    <p>При вводе имени подсказки из медиатеки подбираются локально. По команде «Найти в каталоге» запрос отправляется в Deezer и при необходимости в Apple Music.</p>
    <p>При вставке ссылок ReccoBeats и MusicBrainz получают идентификаторы песен после подтверждения. При поиске ListenBrainz / MusicBrainz, Deezer и Apple Music получают названия, имена или идентификаторы. Для сравнения звучания ReccoBeats получает ID кандидатов и выбранных примеров, в том числе при поиске по избранному. Оценки, названия плейлистов и история остаются на компьютере.</p>
    <p>Фрагменты и обложки загружаются по запросу. Для прослушивания Deezer получает ISRC или название и исполнителя, при необходимости Apple Music получает название и исполнителя. Если фрагмент недоступен и известен ID, загружается официальный плеер Spotify.</p>
    <p>Автосинхронизации с аккаунтом нет. При создании плейлиста после подтверждения Spotify получит название нового списка и ID выбранных записей. Вход проходит в браузере. На компьютере остаётся публичный Client ID, токены на диск не записываются.</p>`,action('import','Импорт музыки','button primary'));
}
function details(t){
  viewed=t;
  dialog('Почему этот трек?',`<div class="detail-title">${cover(t)}${name(t)}<b class="score ${colors(t.score)}">${t.score}%</b></div>
    ${t.credits.length?`<p class="guest-list">Также участвуют: ${esc(t.credits.join(', '))}</p>`:''}
    <div class="tags">${t.tags.slice(0,5).map(s=>`<span>${esc(s)}</span>`).join('')}</div>
    ${t.reasons.map(r=>`<p class="reason">${icon('check',17)}<span>${esc(r)}</span></p>`).join('')}
    ${t.probability!=null?`<p>Лайк ≈ ${t.probability}% · оценок похожей силы: ${t.votes}.</p>`:''}
    ${trackTools(t)}
    <div class="import-links">${action('byThisArtist',icon('artists',17)+'Похожие по исполнителю','link')}${action('scoreInfo','Как считаются проценты?','link')}</div>`,
    action('known',vote(t)===2?'Вернуть в поиск':'Уже знаю','button secondary')+action('spotify',icon('spotify',18)+'Spotify','button secondary')+action('play',icon('play',16)+'Фрагмент','button primary'));
}
async function rate(t,value,reasons=[]){
  const next=vote(t)===value?0:value;
  state.votes=await api('vote',{track:t,value:next,reasons});
  voteMap=Object.fromEntries(state.votes.map(v=>[v.track.key,v.value]));
  if(modal.open)closeDialog();
  if(page==='likes'||page==='home'&&options.mode==='likes'){
    const top=main.scrollTop;
    render();main.scrollTop=top;
  }else if(page==='settings'||page==='insights')render();
  else{drawSidebar();if(page==='home')recoRows();}
  if(currentSong)drawPlayer();
  if(next<0||next===2) toast(next===2?'Знакомый трек исключён из будущих подборок':'Учту в следующих подборках');
}

let queue=[],queueRun=null,currentSong=null,playingIndex=-1,requestId=0,mediaInfo=null,loadingAudio=false,triedSources=new Set();
let holdPlayback=false;
let clipTimer;
const volumeKey='trackmatch.previewVolume',defaultVolume=20;
let volumePercent;
function applyVolume(percent,muted=false){
  volumePercent=percent;
  audio.volume=percent**2/10000;
  audio.muted=muted||percent===0;
}
function loadVolume(){
  try{
    const saved=JSON.parse(localStorage.getItem(volumeKey));
    if(Number.isInteger(saved?.percent)&&saved.percent>=0&&saved.percent<=100&&typeof saved.muted==='boolean')
      return applyVolume(saved.percent,saved.muted);
  }catch{}
  applyVolume(defaultVolume);
}
function resetVolume(){
  applyVolume(defaultVolume);
  try{localStorage.removeItem(volumeKey);}catch{}
}
function changeVolume(percent,muted=false){
  applyVolume(percent,muted);
  paintVolume();
  try{localStorage.setItem(volumeKey,JSON.stringify({percent,muted:audio.muted}));}catch{}
}
function paintVolume(){
  const slider=$('#volume',player),button=$('[data-action=mute]',player);
  const label=`${volumePercent}%${audio.muted?' (звук выключен)':''}`;
  slider.value=volumePercent;
  slider.title='Громкость: '+label;
  slider.setAttribute('aria-valuetext',label);
  paintRange(slider);
  button.innerHTML=icon(audio.muted?'mute':'volume',18);
  button.title=audio.muted?`Включить звук (${volumePercent||defaultVolume}%)`:'Выключить звук';
  button.setAttribute('aria-label',button.title);
}
loadVolume();
function stopPlayer(){
  if(loadingAudio)api('cancelPreview').catch(()=>{});
  clearTimeout(clipTimer);
  requestId++;currentSong=null;mediaInfo=null;playingIndex=-1;
  audio.pause();audio.removeAttribute('src');audio.load();
  player.hidden=true;player.className='';player.innerHTML='';queue=[];queueRun=null;loadingAudio=false;holdPlayback=false;
}
// Keep the iframe isolated from the privileged WebView. Use Spotify's iFrame
// player commands only for this player and only with the exact Spotify origin.
const embedOrigin='https://open.spotify.com';
window.addEventListener('message',event=>{
  if(event.origin!==embedOrigin||event.data?.type!=='ready')return;
  const frame=$('iframe',player);
  if(!frame||event.source!==frame.contentWindow)return;
  event.source.postMessage({command:'load_complete_ack'},embedOrigin);
  if(holdPlayback)event.source.postMessage({command:'pause'},embedOrigin);
});
function pausePlayback(){
  if(!currentSong)return;
  // Invalidate pending preview/play promises before pause can reject them.
  // Otherwise a late response or an AbortError may start another source.
  holdPlayback=true;
  requestId++;
  clearTimeout(clipTimer);
  if(loadingAudio&&!mediaInfo)api('cancelPreview').catch(()=>{});
  audio.pause();
  $('iframe',player)?.contentWindow?.postMessage({command:'pause'},embedOrigin);
  if(loadingAudio){loadingAudio=false;drawPlayer();}
  else updatePlaying();
}
function updatePlaying(){
  $$('.song-row').forEach(row=>{
    const item=displayed[+row.dataset.idx];
    const active=currentSong && item?.key===currentSong.key && (item.entryPos==null||currentSong.entryPos==null||item.entryPos===currentSong.entryPos);
    row.classList.toggle('playing',!!active&&!audio.paused);
    row.classList.toggle('current',!!active);
    const kind=active&&loadingAudio?'loading':active&&!audio.paused?'pause':'play';
    if((row.dataset.sound||'play')!==kind){
      row.dataset.sound=kind;
      const label=kind==='loading'?'<span class="spinner tiny"></span>':icon(kind,16);
      const n=$('.row-number svg',row);if(n)n.outerHTML=icon(kind==='pause'?'pause':'play',16);
      $('.overplay',row).innerHTML=label;
    }
  });
  const toggle=$('[data-action=togglePlay]',player);
  if(toggle){
    toggle.innerHTML=loadingAudio?'<span class="spinner tiny"></span>':icon(audio.paused?'play':'pause',20);
    toggle.title=loadingAudio?'Приостановить загрузку':audio.paused?'Воспроизвести':'Пауза';
    toggle.setAttribute('aria-label',toggle.title);
  }
  updatePlayerRestore();
}
function drawPlayer(){
  if(!currentSong)return;
  const t=currentSong;
  player.hidden=false;
  if(mediaInfo&&!mediaInfo.preview&&!loadingAudio){
    const embedded=/^[A-Za-z0-9]{22}$/.test(t.spotify);
    const frameUrl=embedded?`${embedOrigin}/embed/track/${t.spotify}?theme=0&utm_source=iframe-api`:'';
    if(frameUrl&&$('iframe',player)?.src===frameUrl)return;
    player.className='external-player';
    player.innerHTML=`<div class="identity">${cover(t)}${name(t)}</div>
      ${embedded?`<iframe title="Плеер Spotify" height="80" width="100%" src="${frameUrl}" allow="autoplay; encrypted-media; fullscreen; picture-in-picture" referrerpolicy="strict-origin-when-cross-origin"></iframe>`:`<span class="muted">${t.unidentified?'В выгрузке нет данных для поиска фрагмента.':'Фрагмент недоступен. Попробуй поиск в Spotify.'}</span>`}
      <div class="player-end">${btn('back','back','Предыдущий')}${btn('next','next','Следующий')}${spotify(t)}${btn('stop','x','Закрыть плеер','',17)}</div>`;
    const frame=$('iframe',player);
    if(frame)frame.addEventListener('load',()=>{frame.dataset.loaded='yes';},{once:true});
    updatePlaying();return;
  }
  player.className='';
  player.innerHTML=`<div class="identity">${cover({...t,cover:mediaInfo?.cover||t.cover})}${name(t)}${t.score?heart(t):''}</div>
    <div class="transport"><div class="actions">${btn('back','back','Предыдущий','',17)}${btn('togglePlay','play','Воспроизвести','play-toggle')}${btn('next','next','Следующий','',17)}</div>
    <div class="progress"><span id="elapsed">0:00</span><input type="range" min="0" max="100" step=".1" value="0" id="seek" aria-label="Позиция"><span id="duration">0:00</span></div></div>
    <div class="player-end">${mediaInfo?action('mediaSource',`Фрагмент · ${esc(mediaInfo.source)}`,'credit'):`<span class="credit">${loadingAudio?'Ищу фрагмент…':'На паузе'}</span>`}${action('mute','','iconbtn')}<input id="volume" aria-label="Громкость" type="range" min="0" max="100">${spotify(t)}${btn('stop','x','Закрыть плеер','',16)}</div>`;
  paintVolume();updateTime();updatePlaying();
}
function paintRange(input){input.style.setProperty('--pos',input.value+'%');}
function updateTime(){
  if(!$('#seek'))return;
  $('#elapsed').textContent=time(audio.currentTime);$('#duration').textContent=time(audio.duration);
  $('#seek').value=audio.duration?audio.currentTime/audio.duration*100:0;paintRange($('#seek'));
}
function useExternal(t){
  clearTimeout(clipTimer);requestId++;loadingAudio=false;
  mediaInfo={preview:'',source:'Spotify'};
  audio.pause();audio.removeAttribute('src');audio.load();drawPlayer();
}
function recoverAudio(t,req){
  if(holdPlayback||req!==requestId||!currentSong||!mediaInfo?.preview)return;
  const source=mediaInfo.source;
  triedSources.add(source);
  if(triedSources.size<2)play(t,source);
  else useExternal(t);
}
async function play(t,skip=''){
  if(!t)return;
  if(!skip&&currentSong?.key===t.key&&audio.getAttribute('src')&&currentSong.entryPos===t.entryPos&&!audio.ended&&!audio.error){togglePlay();return;}
  holdPlayback=false;
  const req=++requestId;
  clearTimeout(clipTimer);
  if(!skip)triedSources=new Set();
  audio.pause();audio.removeAttribute('src');audio.load();
  currentSong=t;mediaInfo=null;loadingAudio=true;drawPlayer();
  try{
    const media=await api('preview',{track:t,refresh:!!skip,skip});
    if(req!==requestId)return;
    mediaInfo=media;
    if(!media.preview||triedSources.has(media.source)){useExternal(t);return;}
    audio.src=media.preview;
    clipTimer=setTimeout(()=>recoverAudio(t,req),10500);
    await audio.play();
    if(req===requestId){
      clearTimeout(clipTimer);loadingAudio=false;
      if(media.cover&&!t.cover){
        t.cover=media.cover;
        for(const row of $$('.song-row'))if(displayed[+row.dataset.idx]?.key===t.key){const old=$('.cover',row);if(old)old.outerHTML=cover(t);}
      }
      drawPlayer();
    }
  }catch(e){
    if(req!==requestId)return;
    if(mediaInfo?.preview)recoverAudio(t,req);else useExternal(t);
  }
}
function togglePlay(){
  if(!currentSong)return;
  if(loadingAudio||!audio.paused){pausePlayback();return;}
  if(!mediaInfo||audio.error){play(currentSong);return;}
  if(!audio.getAttribute('src'))return;
  holdPlayback=false;
  const req=requestId;
  audio.play().catch(()=>recoverAudio(currentSong,req));
}
function step(delta){
  if(!queue.length)return;
  playingIndex=(playingIndex+delta+queue.length)%queue.length;play(queue[playingIndex]);
}
audio.ontimeupdate=updateTime;audio.ondurationchange=updateTime;
audio.onplay=updatePlaying;audio.onpause=updatePlaying;
audio.onended=()=>{if(!holdPlayback&&playingIndex<queue.length-1)step(1);else updatePlaying();};
audio.onerror=()=>{if(!loadingAudio&&currentSong&&audio.getAttribute('src'))recoverAudio(currentSong,requestId);};

document.addEventListener('click',async event=>{
  const el=event.target.closest('button');
  if(!el)return;
  const a=el.dataset.action;
  if(busy&&a!=='cancel')return;
  const row=el.closest('[data-idx]');
  const priorIndex=el.closest('[data-prior]')?.dataset.prior;
  const prior=priorIndex==null?null:priorTracks(archived||state.current)[+priorIndex];
  const t=row?displayed[+row.dataset.idx]:prior?prior.track:player.contains(el)?currentSong:viewed;
  try {
    if(el.dataset.page){go(el.dataset.page);return;}
    if(el.dataset.list){go('library',el.dataset.list);return;}
    if(el.dataset.run){
      const result=await api('run',{run:+el.dataset.run});
      if(result){page='home';archived=result;filter=0;order='smart';limit=100;render(true);}return;
    }
    if(el.dataset.mode){draft.mode=el.dataset.mode;drawOptions();return;}
    if(el.dataset.undo){await rate(state.votes[+el.dataset.undo].track,0);return;}
    if(el.dataset.listen){
      const track=state.votes[+el.dataset.listen].track;
      queueRun=null;queue=state.votes.filter(v=>v.value!==1).map(v=>v.track);playingIndex=queue.indexOf(track);
      closeDialog();await play(track);return;
    }
    switch(a){
      case 'home':go('home');break;
      case 'showUpdates':go('settings');break;
      case 'checkUpdates':await checkUpdates(true);break;
      case 'openRelease':await api('openRelease');break;
      case 'guide':miniGuide();break;
      case 'presets':presetsDialog();break;
      case 'savePreset':editPreset();break;
      case 'confirmPreset':await savePreset();break;
      case 'backOptions':drawOptions();break;
      case 'soundOptions':openSound();break;
      case 'resetSound':resetSound();break;
      case 'blocklist':blocklistDialog();break;
      case 'voices':voiceDialog();break;
      case 'voiceThis':voiceDialog(t.artist,'track');break;
      case 'voiceFilters':voiceDialog('','filters');break;
      case 'blockThis':await setBlock(t.artist,true);break;
      case 'addBlock':await setBlock($('#blockName').value,true,true);break;
      case 'removeBlock':await setBlock(state.blockedArtists[+el.dataset.index],false,true);break;
      case 'loadPreset':loadPreset(+el.dataset.index);break;
      case 'deletePreset':deletePreset(+el.dataset.index);break;
      case 'confirmDeletePreset':await removePreset(+el.dataset.index);break;
      case 'similar':await moreLike(t);break;
      case 'replace':await replaceOne(t);break;
      case 'cancelSwap':await cancelSwap();break;
      case 'replacements':replacementDialog();break;
      case 'restore':await restoreOne(el.dataset.previous);break;
      case 'showSwap':showSwap(el.dataset.key);break;
      case 'spotifyExport':pausePlayback();spotifyExport(page==='library'&&chosen.size?displayed.filter(t=>chosen.has(t.key)):displayed);break;
      case 'confirmNegative':await rate(t,-1,$$('[name=reason]:checked',modal).map(i=>i.value));break;
      case 'import':importDialog();break;
      case 'clipboard':await inspectLinks('',true);break;
      case 'exportHelp':exportHelp();break;
      case 'historyHelp':historyHelp();break;
      case 'exportify':await api('exportify');break;
      case 'importLinks':await importLinks();break;
      case 'openImported':go('library',options.playlist);break;
      case 'findImported':{
        const recent=+($('#quickRecent')?.value||0);
        if(recent)options={...options,mode:'recent',recent};
        closeDialog();render();await find();break;
      }
      case 'choose':await doImport(false);break;
      case 'paste':pasteDialog();break;
      case 'submitPaste':await doImport(true);break;
      case 'privacy':await api('privacy');break;
      case 'close':closeDialog();break;
      case 'cancel':await api('cancel');break;
      case 'options':openOptions();break;
      case 'likesSearch':openOptions('likes');break;
      case 'artists':openOptions('artists');break;
      case 'byThisArtist':openOptions('artists',t.artist);break;
      case 'allModes':draft.mode=gridMode;drawOptions();break;
      case 'pickSongs':chosen=new Set(draft.selected);go('library');break;
      case 'applyOptions':case 'applyFind':
        if(draft.mode==='artists'&&!draft.artists.length)return;
        if(!validDraft())break;
        options=structuredClone(draft);chosen=new Set(options.selected);closeDialog();
        if(a==='applyFind'){render();await find();}else{go('home');toast('Настройки применены к следующему поиску');}break;
      case 'find':await find();break;
      case 'scoreInfo':scoreInfo();break;
      case 'resultInfo':resultInfo();break;
      case 'dataInfo':dataInfo();break;
      case 'filter':dialog('Фильтр совпадений',range('threshold','Минимальное совпадение',filter),action('resetFilter','Сбросить','button secondary')+action('filterApply','Применить','button primary'));break;
      case 'resetFilter':case 'filterApply':filter=a==='resetFilter'?0:+$('#threshold').value;closeDialog();render();break;
      case 'more':limit+=100;page==='library'?libraryRows():recoRows();break;
      case 'export':if(!displayed.length)toast('Список пуст');else if(await api('export',displayed))toast('Список сохранён');break;
      case 'like':await rate(t,1);break;
      case 'dislike':if(vote(t)===-1)await rate(t,-1);else negativeDialog(t);break;
      case 'known':await rate(t,2);break;
      case 'details':details(t);break;
      case 'spotify':pausePlayback();await api('spotify',t);break;
      case 'selectOne':chosen.has(t.key)?chosen.delete(t.key):chosen.add(t.key);librarySelection();break;
      case 'selectionSearch':openOptions(chosen.size?'manual':list?'playlist':'all');break;
      case 'deselect':chosen.clear();librarySelection();break;
      case 'play':{
        if(modal.open)closeDialog();
        queueRun=canReplace()?state.history[0].id:null;
        queue=displayed.slice();
        if(prior){
          const index=queue.indexOf((archived||state.current).tracks[prior.index]);
          if(index<0)queue=[t];else queue.splice(index,0,t);
        }
        playingIndex=queue.indexOf(t);await play(t);break;
      }
      case 'togglePlay':togglePlay();break;
      case 'back':step(-1);break;
      case 'next':step(1);break;
      case 'mute':changeVolume(volumePercent||defaultVolume,!audio.muted);break;
      case 'stop':stopPlayer();updatePlaying();break;
      case 'mediaSource':if(mediaInfo?.url)await api('mediaSource',{url:mediaInfo.url});else toast('Ссылка на трек недоступна');break;
      case 'clear':dialog('Удалить все данные?',`<p>Будут удалены медиатека, история, оценки, отметки вокала, пресеты, чёрный список, кэш и настройки ${esc(state.appName)} для текущего пользователя Windows. Исходные файлы, аккаунт Spotify и настройки обновлений останутся без изменений.</p>`,action('close','Отмена','button secondary')+action('confirmClear','Удалить','button red'));break;
      case 'confirmClear':stopPlayer();resetUpdates();loading('Удаление данных','Очищаю медиатеку…');init(await api('clear'));resetVolume();busy=false;closeDialog();stagedText='';stagedName='';toast('Личные данные удалены');break;
      case 'blocked':{
        const rows=state.votes.map((v,i)=>v.value===1?'':`<div class="line hidden-song"><button data-listen="${i}" class="iconbtn" title="Слушать фрагмент">${icon('play',17)}</button>${name(v.track)}<button class="link" data-undo="${i}">Вернуть</button></div>`).join('');
        dialog('Скрытые треки',rows||'<p>Здесь будут знакомые треки и песни, которые тебе не понравились.</p>');break;
      }
      case 'license':dialog('Onest · SIL Open Font License',`<pre>${esc(await (await fetch('OFL.txt')).text())}</pre>`);break;
    }
  }catch(e){showError(e);}
});
document.addEventListener('input',({target:el})=>{
  if(el.matches('[data-weight]'))return;
  if(el.matches('[data-sound]')){updateSound(el);return;}
  if(el.id==='query'){query=el.value;libraryRows();return;}
  if(el.type!=='range')return;
  if(el.id==='volume'){changeVolume(el.valueAsNumber);return;}
  paintRange(el);
  const output=el.parentElement.querySelector('output');
  if(output)output.textContent=el.value+'%';
  if(el.id==='seek'&&audio.duration)audio.currentTime=audio.duration*el.value/100;
  if(el.id==='variety')draft.variety=+el.value;
  if(el.id.startsWith('mix'))draft.mix[+el.id[3]]=+el.value;
});
document.addEventListener('change',({target:el})=>{
  if(el.id==='autoUpdates'){setAutoUpdates(el.checked);return;}
  if(el.matches('[data-sound]')){updateSound(el);return;}
  if(el.id==='deep' || el.id==='neverRepeat'){
    draft[el.id]=el.checked;
    if(el.id==='neverRepeat')$('#hidePrevious').disabled=el.checked;
    return;
  }
  if(el.id==='sort'){order=el.value;recoRows();}
  if(el.id==='libSort'){libSort=el.value;libraryRows();}
  if(el.dataset.check){const t=displayed[+el.dataset.check];el.checked?chosen.add(t.key):chosen.delete(t.key);librarySelection();}
  if(el.id==='selectAll'){for(const t of displayed)if(!t.unidentified)el.checked?chosen.add(t.key):chosen.delete(t.key);librarySelection();}
  if(modal.contains(el)&&draft&&['recent','order','period','playlist','count','russianShare','newArtists','hidePrevious'].includes(el.id)){
    draft[el.id]=el.type==='checkbox'?el.checked:['playlist','order'].includes(el.id)?el.value:+el.value;
    if(el.id==='playlist'||el.id==='order')drawOptions();
  }
});
document.addEventListener('error',({target:el})=>{if(el.tagName==='IMG')el.remove();},true);
function isEditable(el){return ['INPUT','TEXTAREA','SELECT'].includes(el.tagName)||el.isContentEditable;}
document.addEventListener('paste',e=>{
  if(!state||busy||isEditable(e.target))return;
  const text=e.clipboardData?.getData('text/plain')||'';
  if(looksLikeLinks(text)){e.preventDefault();inspectLinks(text);}
  else if(e.clipboardData?.types.includes('text/html')){e.preventDefault();inspectLinks(e.clipboardData.getData('text/html'));}
});
document.addEventListener('dragover',e=>{e.preventDefault();if(!busy)e.dataTransfer.dropEffect='copy';});
document.addEventListener('drop',e=>{
  e.preventDefault();if(!state||busy)return;
  const files=Array.from(e.dataTransfer.files);
  if(files.length){doImport(false,files);return;}
  const text=e.dataTransfer.getData('text/uri-list')||e.dataTransfer.getData('text/plain');
  if(text)inspectLinks(text);
});
modal.addEventListener('cancel',e=>{e.preventDefault();if(busy)api('cancel');else closeDialog();});
modal.addEventListener('click',e=>{if(e.target===modal&&!busy){const r=modal.getBoundingClientRect();if(e.clientX<r.left||e.clientX>r.right||e.clientY<r.top||e.clientY>r.bottom)closeDialog();}});
document.addEventListener('keydown',e=>{
  if(state&&!busy&&e.ctrlKey&&!e.altKey&&e.code==='KeyV'&&!isEditable(e.target)){
    e.preventDefault();if(!e.repeat)inspectLinks('',true);return;
  }
  if(e.code==='Escape'&&!modal.open&&pendingSwap){e.preventDefault();cancelSwap().catch(showError);return;}
  if(e.code==='Space'&&!modal.open&&currentSong&&!isEditable(e.target)&&!e.target.closest?.('#toast button,#updates button,.restore-song,.swap-cancel')){e.preventDefault();togglePlay();}
});
// Long-running windows also get new releases. The native daily cache is
// authoritative across launches and other windows of the same profile.
function checkWhileOpen(){
  if(!state?.autoUpdates||busy||updateResult?.available||document.hidden)return;
  if(updateResult?.checkedAt*1000+86400000>Date.now())return;
  return checkUpdates(false);
}
api('state').then(result=>{
  init(result);
  if(result.updateNotice)api('updateReady').catch(()=>{});
  setInterval(checkWhileOpen,3600000);
  checkUpdates(false);
}).catch(showError);
