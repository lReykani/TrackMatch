'use strict';

const soundFields={
  energy:['Энергия','Спокойная','Средняя','Высокая'],
  mood:['Настроение','Грустное','Нейтральное','Радостное'],
  heavy:['Тяжесть ≈','Лёгкая','Средняя','Тяжёлая'],
  aggression:['Агрессивность ≈','Низкая','Средняя','Высокая'],
  popularity:['Подписчики в Deezer','Меньше 50 тыс.','От 50 до 500 тыс.','От 500 тыс.']
};
const voiceLabels={vocal:'С вокалом',female:'Женский вокал',male:'Мужской вокал',instrumental:'Инструментальная',mixed:'Смешанный вокал'};
const filterCount=d=>Object.values(d.filters).filter(Boolean).length;
const savePresetButton=()=>action('savePreset',icon('bookmark',16)+'Пресет','link save-preset','title="Сохранить настройки как пресет"');
function searchShortcuts(){
  const n=filterCount(options);
  return `<div class="quick-settings">
    ${action('soundOptions',icon('waves',16)+'Звучание и новинки'+(n?' · '+n:''),'link'+(n?' active':''))}
    ${action('options',icon('sliders',15)+(options.deep?'Глубокий поиск':'Параметры')+' · '+amount(options.count),'link')}
    ${action('presets',icon('bookmark',15)+'Пресеты','link')}
    ${options.neverRepeat?`<small>${icon('check',13)} Без повторов</small>`:''}
  </div>`;
}
function soundContent(d){
  const f=d.filters;
  function select(key,label,values){
    return `<label>${label}<select data-sound="${key}">${values.map(([v,text])=>option(v,text,f[key])).join('')}</select></label>`;
  }
  const bpm=(key,title)=>`<label>${title}<input type="number" min="1" max="350" step="1" data-sound="${key}" value="${f[key]||''}" placeholder="Любой"></label>`;
  return `<div class="sound-fields">
    ${select('days','Дата релиза',[[0,'За всё время'],[7,'За 7 дней'],[30,'За 30 дней'],[90,'За 90 дней']])}
    ${select('voice','Вокал',[['','Любой'],...Object.entries(voiceLabels).filter(([k])=>k!=='mixed')])}
    ${Object.entries(soundFields).map(([key,[title,...names]])=>select(key,title,[[0,'Без ограничений'],...names.map((n,i)=>[i+1,n])])).join('')}
    <div class="tempo">${bpm('minBpm','BPM от')}${bpm('maxBpm','BPM до')}</div></div>
    <small>Все условия действуют вместе. Записи без нужных данных пропускаются. Вокал определяем по тегам и твоим отметкам, инструментальную музыку — также по характеристикам. Тяжесть и агрессивность приблизительные. Дата релиза может относиться к переизданию.</small>
    <span class="error" id="soundError" role="alert"></span>
    <div class="sound-bottom">${action('voiceFilters','Мои отметки вокала','link')}${action('resetSound','Сбросить фильтры','link')}</div>`;
}
function discoveryControls(d){
  return `<div class="discovery-controls">
    <label class="line"><span>${icon('search',16)}Глубокий поиск</span><input id="deep" class="switch" type="checkbox" ${d.deep?'checked':''}></label>
    <small>Больше кандидатов и до 400 исходных треков. Займёт дольше.</small>
    <details id="sound"><summary>${icon('waves',17)} Звучание и новинки <span id="activeFilters">${filterCount(d)||''}</span>${icon('down',16)}</summary>
      <div id="soundContent">${soundContent(d)}</div></details></div>`;
}
function openSound(){
  openOptions();
  $('#sound').open=true;
  $('#sound').scrollIntoView({block:'start'});
}
function updateSound(el){
  const key=el.dataset.sound;
  draft.filters[key]=key==='voice'?el.value:+el.value;
  $('#activeFilters').textContent=filterCount(draft)||'';
  $('#soundError').textContent=bpmError();
}
function bpmError(){
  const {minBpm:lo,maxBpm:hi}=draft.filters;
  if([lo,hi].some(x=>!Number.isInteger(x)||x<0||x>350))return 'Укажи целое число до 350 BPM.';
  return hi&&lo>hi?'Проверь порядок границ BPM.':'';
}
function resetSound(){
  const f=draft.filters;
  for(const k in f)f[k]=k==='voice'?'':0;
  $('#soundContent').innerHTML=soundContent(draft);
  $('#activeFilters').textContent='';
}
function validDraft(){
  if(draft.mode==='likes'&&!hasLikes()){drawOptions();return false;}
  const error=bpmError();
  if(!error)return true;
  if($('#sound')){
    $('#sound').open=true;$('#soundError').textContent=error;
    $('#soundError').scrollIntoView({block:'center'});
  }else drawOptions();
  return false;
}
function editPreset(){
  if(!validDraft())return;
  if(draft.mode==='manual'&&!draft.selected.length){
    dialog('Какие треки сохранить?',`<p>Отметь песни в медиатеке и нажми «По выбранным». Затем сохрани пресет.</p>`,
      action('backOptions','Назад','button secondary')+action('pickSongs','В медиатеку','button primary'));return;
  }
  const info=draft.mode==='likes'?'Сохраним настройки поиска. При каждом запуске пресета заново возьмём треки из избранного.':
    'Вместе с основой поиска сохранятся веса, фильтры и размер подборки.';
  dialog('Сохранить пресет',`<p>${info}</p>
    <label class="field">Название<input id="presetName" maxlength="60" autocomplete="off" placeholder="Например, тяжёлый микс"></label>
    <small id="overwrite" role="status"></small>`,
    action('backOptions','Назад','button secondary')+action('confirmPreset','Сохранить','button primary','disabled'));
  const input=$('#presetName'),save=$('[data-action=confirmPreset]');
  input.oninput=()=>{
    const exists=state.presets.some(p=>p.name.toLowerCase()===input.value.trim().toLowerCase());
    save.disabled=!input.value.trim();
    save.textContent=exists?'Обновить':'Сохранить';
    $('#overwrite').textContent=exists?'Пресет с таким именем уже есть. Его настройки будут заменены.':'';
  };
  input.onkeydown=e=>{if(e.key==='Enter'&&save.textContent==='Сохранить')save.click();};
  input.focus();
}
async function savePreset(){
  const name=$('#presetName').value.trim();
  if(!name)return;
  state.presets=await api('preset',{name,options:searchOptions(draft)});
  drawSidebar();drawOptions();
  const b=$('[data-action=savePreset]',modal);
  b.innerHTML=icon('check',16)+'Сохранено';
  setTimeout(()=>{if(b.isConnected)b.innerHTML=icon('bookmark',16)+'Пресет';},1700);
}
function presetsDialog(){
  const items=state.presets.map(({name,options:o},i)=>`<div class="preset-row">
    <button data-action="loadPreset" data-index="${i}"><span class="tile">${icon(o.mode==='artists'?'artists':o.mode==='likes'?'heart':'bookmark',18)}</span>
    <span class="name"><strong>${esc(name)}</strong><small>${esc(modeLabel(o))} · ${amount(o.count)}${o.deep?' · Глубокий поиск':''}</small></span>${icon('right',16)}</button>
    ${action('deletePreset',icon('trash',16),'iconbtn danger',`data-index="${i}" title="Удалить пресет" aria-label="Удалить ${esc(name)}"`)}</div>`).join('');
  dialog('Мои пресеты',items?`<p>Открой пресет, проверь параметры и запусти подбор.</p>${items}`:
    `<section class="empty preset-empty"><div class="empty-icon">${icon('bookmark',28)}</div><h3>Сохрани любимые сочетания</h3>
    <p>Выбери исполнителей или другой источник, настрой поиск и нажми «Пресет» внизу окна.</p></section>`,
    action('artists',icon('artists',17)+'По исполнителям','button secondary')+action('options','Настроить поиск','button primary'));
}
function loadPreset(i){
  startDraft(state.presets[i].options);
  drawOptions();
}
function deletePreset(i){
  dialog('Удалить пресет?',`<p>«${esc(state.presets[i].name)}» исчезнет из списка. Подборки останутся в истории.</p>`,
    action('presets','Отмена','button secondary')+action('confirmDeletePreset','Удалить','button red',`data-index="${i}"`));
}
async function removePreset(i){
  state.presets=await api('preset',{name:state.presets[i].name});
  drawSidebar();presetsDialog();
}
function blocklistDialog(){
  dialog('Чёрный список',`<p>Скрывает исполнителей из следующих подборок. Добавляй имена прямо из карточки трека или введи точное имя ниже.</p>
    <div class="block-add"><label class="search">${icon('ban',17)}<input id="blockName" maxlength="400" placeholder="Имя исполнителя" aria-label="Имя исполнителя"></label>
    ${action('addBlock','Добавить','button secondary','disabled')}</div>
    ${state.blockedArtists.map((artist,i)=>`<div class="line blocked-artist"><span>${esc(artist)}</span>${action('removeBlock','Вернуть','link',`data-index="${i}"`)}</div>`).join('')||'<small>В списке пока никого нет.</small>'}`,
    action('close','Готово','button primary'));
  const input=$('#blockName'),add=$('[data-action=addBlock]');
  input.oninput=()=>add.disabled=!artistKey(input.value);
  input.onkeydown=e=>{if(e.key==='Enter')add.click();};
}
async function setBlock(artist,block,manage=false){
  state.blockedArtists=await api('blockArtist',{artist,block});
  if(page==='settings')render();
  if(manage)blocklistDialog();
  else{closeDialog();toast('Исполнитель скрыт. Вернуть его можно в настройках.');}
}
function negativeDialog(t){
  viewed=t;
  const reasons=[['voice','Не нравится вокал'],['slow','Слишком медленно'],['heavy','Слишком тяжело'],['artist','Не нравится исполнитель'],['style','Не моё звучание']];
  dialog('Что не понравилось?',`<div class="detail-title">${cover(t)}${name(t)}</div>
    <p>Можно выбрать несколько причин или просто поставить оценку. Это повлияет на следующие подборки.</p>
    <div class="reason-grid">${reasons.map(([key,text])=>`<label><input type="checkbox" name="reason" value="${key}">${text}</label>`).join('')}</div>`,
    action('close','Отмена','button secondary')+action('confirmNegative',icon('dislike',17)+'Не нравится','button primary'));
}
const canReplace=()=>page==='home'&&!archived&&!!state?.history.length;
function trackTools(t){
  const data=[],a=t.audio;
  if(a)data.push(Math.round(a.tempo)+' BPM','Энергия '+Math.round(a.energy*100)+'%','Позитивность '+Math.round(a.valence*100)+'%');
  if(t.heaviness!=null)data.push('Тяжесть ≈ '+t.heaviness+'%');
  if(t.aggression!=null)data.push('Агрессивность ≈ '+t.aggression+'%');
  if(t.vocals)data.push(voiceLabels[t.vocals]+(t.personalVoice?' · твоя отметка':''));
  if(t.fans!=null)data.push(fmt(t.fans)+' подписчиков в Deezer');
  if(t.release)data.push('Релиз '+t.release.split('-').reverse().join('.'));
  const blocked=state.blockedArtists.findIndex(n=>artistKey(n)===artistKey(t.artist));
  return `<div class="timbre">${data.map(x=>`<span>${esc(x)}</span>`).join('')}</div>
    ${action('voiceThis','Указать вокал исполнителя','link voice-link')}
    <div class="tools-row">${action('similar',icon('sparkle',16)+'Больше похожих','button secondary')}
    ${canReplace()?action('replace',icon('swap',16)+'Заменить','button secondary'):''}
    ${blocked<0?action('blockThis',icon('ban',17),'iconbtn danger','title="Скрыть исполнителя" aria-label="Скрыть исполнителя"'):action('blocklist','В чёрном списке','link')}</div>`;
}
function voiceDialog(artist='',source='settings'){
  const choices=['female','male','mixed','instrumental'];
  const current=state.voiceHints.find(h=>artistKey(h.artist)===artistKey(artist));
  dialog('Мои отметки вокала',`<p>Какой вокал обычно встречается у исполнителя? Если у песни нет уточняющих тегов, TrackMatch учтёт твою отметку при следующем поиске. Инструментальные записи останутся инструментальными.</p>
    <label class="field">Исполнитель<input id="voiceArtist" value="${esc(artist)}" placeholder="Имя из медиатеки или каталога" maxlength="400" list="voiceMatches" autocomplete="off"></label>
    <datalist id="voiceMatches"></datalist>
    ${selectField('voiceType','Обычный вокал',choices.map(k=>[k,voiceLabels[k]]),current?.voice)}
    <div class="voice-rows"></div>`,
    action('voiceBack',source==='settings'?'Готово':'Назад','button secondary')+action('voiceSave','Сохранить','button primary'));
  const input=$('#voiceArtist'),select=$('#voiceType'),save=$('[data-action=voiceSave]',modal);
  const index=cachedArtists??=artistIndex(state.songs);
  function draw(){
    $('.voice-rows',modal).innerHTML=state.voiceHints.map(({artist,voice},i)=>`<div class="line blocked-artist">
      <button class="link" data-edit="${i}" title="${esc(artist)}"><span>${esc(artist)}</span></button><small>${voiceLabels[voice]}</small>
      ${action('removeVoice',icon('trash',15),'iconbtn danger',`data-remove-voice="${i}" aria-label="Удалить отметку: ${esc(artist)}"`)}</div>`).join('');
  }
  function update(){
    const k=artistKey(input.value),hint=state.voiceHints.find(h=>artistKey(h.artist)===k);
    save.disabled=!k;
    save.textContent=hint?'Обновить':'Сохранить';
    if(hint)select.value=hint.voice;
    $('#voiceMatches').innerHTML=matchArtists(index,input.value).slice(0,10).map(a=>`<option value="${esc(a.name)}"></option>`).join('');
  }
  async function write(artist,voice){
    try{
      state.voiceHints=await api('setVoice',{artist,voice});
      if(page==='settings')render();
      if(!input.isConnected)return;
      input.value='';draw();update();
      if(voice)save.textContent='Сохранено';
    }catch(e){showError(e);}
  }
  $('.voice-rows',modal).onclick=e=>{
    const b=e.target.closest('button');
    if(!b)return;
    if(b.dataset.edit!==undefined){
      input.value=state.voiceHints[+b.dataset.edit].artist;update();select.focus();
    }else if(b.dataset.removeVoice!==undefined)write(state.voiceHints[+b.dataset.removeVoice].artist,'');
  };
  input.oninput=update;
  save.onclick=()=>write(input.value.trim(),select.value);
  $('[data-action=voiceBack]',modal).onclick=()=>{
    if(source==='track')details(viewed);
    else if(source==='filters'){drawOptions();$('#sound').open=true;$('#sound').scrollIntoView({block:'start'});}
    else closeDialog();
  };
  draw();update();
}
async function moreLike(t){
  const reference={artist:t.artist,title:t.title,album:t.album,spotify:t.spotify,isrc:t.isrc,mbid:t.mbid||'',cover:t.cover||'',
    tags:t.tags||t.info?.genres||[],credits:t.credits||t.info?.guests||[],audio:t.audio||t.info?.audio||null};
  options={...options,mode:'similar',reference};
  closeDialog();go('home');await find();
}
const reduceMotion=matchMedia('(prefers-reduced-motion: reduce)');
let pendingSwap=null;
const restoreButton=(t,label='Вернуть')=>action('restore',icon('undo',15)+label,'link restore-song',
  `data-previous="${esc(t.key)}" title="Вернуть в подборку: ${esc(t.artist)} — ${esc(t.title)}"`);
function updatePlayerRestore(){
  const host=$('.identity .name',player);
  if(!host)return;
  const link=$('.restore-song',host);
  const entry=canReplace()&&state.current?.replaced?.find(r=>r.track.key===currentSong?.key);
  if(link&&link.dataset.previous!==entry?.track.key)link.remove();
  if(entry&&!link?.isConnected)host.insertAdjacentHTML('beforeend',restoreButton(entry.track,'В подборку'));
}
function priorTracks(run){
  // Older versions kept the song but didn't record which row it came from.
  return [...run.replaced,...run.removed.map(track=>({track}))];
}
function replacementDialog(){
  const run=archived||state.current;
  const editable=canReplace()&&run.replaced.length;
  const rows=priorTracks(run).map(({index,track},i)=>{
    const now=run.tracks[index];
    const caption=now?`Сейчас: ${now.artist} — ${now.title}`:'Замена из прошлой версии';
    return `<div class="prior-song" data-prior="${i}">
      ${previewButton(track)}<div>${name(track)}<small title="${esc(caption)}">${esc(caption)}</small></div>
      ${spotify(track)}${editable&&now?restoreButton(track):''}</div>`;
  }).join('');
  const hint=editable?'Послушай прежнюю песню или верни её на своё место. Второй вариант останется здесь.':
    'Нажми на обложку, чтобы послушать прежнюю песню, или открой её в Spotify.';
  dialog('Замены в подборке',`<p>${hint}</p>${rows}`,
    action('close','Готово','button secondary'),'wide');
}
function restoreOne(key){
  if(!canReplace())return;
  const entry=state.current.replaced.find(r=>r.track.key===key);
  if(entry)return replaceOne(state.current.tracks[entry.index],key);
}
function swapRow(key){
  if(!canReplace())return null;
  const index=displayed.findIndex(t=>t.key===key);
  return $(`#rows .song-row[data-idx="${index}"]`);
}
function paintSwap(){
  if(!canReplace())return;
  for(const button of $$('#rows [data-action=replace],#summary [data-action=replacements],#player .restore-song'))button.disabled=!!pendingSwap;
  const row=pendingSwap&&swapRow(pendingSwap.key);
  if(!row||row.classList.contains('swapping'))return;
  row.classList.remove('swap-arrival');
  row.classList.add('swapping');
  row.setAttribute('aria-busy','true');
  $('.meter',row).insertAdjacentHTML('afterend',action('cancelSwap','<span class="swap-spinner"></span>Отмена','link swap-cancel',
    'title="Отменить замену (Esc)" aria-label="Отменить замену"'));
}
async function cancelSwap(){
  if(!pendingSwap?.searching)return;
  pendingSwap.searching=false;
  await api('cancel');
}
function showSwap(key){
  hideToast();
  if(!canReplace())return;
  if(!swapRow(key)&&filter){filter=0;render();}
  const row=swapRow(key);
  if(!row)return;
  row.scrollIntoView({block:'center',behavior:reduceMotion.matches?'instant':'smooth'});
  row.classList.remove('swap-arrival');
  requestAnimationFrame(()=>highlightSwap(row));
}
function highlightSwap(row){
  for(const previous of $$('#rows .swap-arrival'))previous.classList.remove('swap-arrival');
  row.classList.add('swap-arrival');
  clearTimeout(row.swapTimer);
  row.swapTimer=setTimeout(()=>row.classList.remove('swap-arrival'),2900);
}
function syncQueue(run,original,next){
  if(queueRun!==run)return;
  const at=queue.findIndex(t=>t.key===original.key);
  if(at<0)return;
  const present=queue.findIndex(t=>t.key===next.key);
  if(at===playingIndex){
    // Finish the old clip at its current position, then play its replacement.
    if(present>=0){
      queue.splice(present,1);
      if(present<playingIndex)playingIndex--;
    }
    queue.splice(playingIndex+1,0,next);
  }else if(present>=0){
    queue.splice(at,1);
    if(at<playingIndex)playingIndex--;
  }else queue[at]=next;
}
async function replaceOne(t,previous=''){
  if(!canReplace()||pendingSwap)return;
  const index=state.current.tracks.findIndex(x=>x.key===t.key);
  if(index<0)return;
  const session=state,run=state.history[0].id;
  closeDialog();hideToast();
  const focused=swapRow(t.key)?.contains(document.activeElement);
  pendingSwap={key:t.key,searching:true};
  paintSwap();
  try{
    const result=await api(previous?'restore':'replace',{run,key:t.key,previous});
    pendingSwap.searching=false;
    const old=swapRow(t.key);
    if(old&&!reduceMotion.matches&&!document.hidden){
      const exit=old.animate([{opacity:1,transform:'none'},{opacity:.12,transform:'translateY(-9px) scale(.988)'}],
        {duration:165,easing:'cubic-bezier(.4,0,.8,.6)',fill:'forwards'});
      await exit.finished.catch(()=>{});
    }
    if(state!==session||state.history[0]?.id!==run)return;
    const next=result.tracks[index];
    syncQueue(run,t,next);
    state.current=result;
    if(!canReplace()){updatePlayerRestore();return;}
    pendingSwap=null;
    recoRows({from:t.key,to:next.key});
    const row=swapRow(next.key),rect=row?.getBoundingClientRect();
    if(row)highlightSwap(row);
    if(focused&&row&&document.activeElement===document.body)$('[data-action=replace]',row).focus({preventScroll:true});
    const outside=!row||rect.top<0||rect.bottom>main.clientHeight;
    const reveal=outside?action('showSwap',row?'Показать':'Снять фильтр','link',`data-key="${esc(next.key)}"`):'';
    const message=!row?'Новый трек скрыт фильтром совпадений':outside||previous?
      `${previous?'Возвращён':'Новый трек'}: ${next.artist} — ${next.title}`:
      `${currentSong?.key===t.key?'В плеере':'Было'}: ${t.artist} — ${t.title}`;
    toast(message,reveal+restoreButton(t,previous?'Отменить':'Вернуть'),row);
  }catch(error){
    toast(error.message==='Отменено'?'Замена отменена':error.message);
  }finally{
    pendingSwap=null;
    const row=swapRow(t.key);
    if(row){
      row.classList.remove('swapping');
      row.removeAttribute('aria-busy');
      $('.swap-cancel',row)?.remove();
    }
    paintSwap();
  }
}
