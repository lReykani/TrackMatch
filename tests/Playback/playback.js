'use strict';
const check=(ok,msg)=>{if(!ok)throw new Error(msg);};
const click=selector=>{
  const el=$(selector);
  check(el&&!el.disabled,'Unavailable: '+selector);
  el.click();
};
async function until(predicate,label) {
  const start=performance.now();
  while(!predicate()){
    check(performance.now()-start<5500,`Timeout: ${label}. ${modal.innerText} ${$('#toast').innerText} ${JSON.stringify([audio.currentTime,audio.paused,audio.error?.message,audio.src,mediaInfo?.source,loadingAudio,errors,messages])}`);
    await new Promise(resolve=>setTimeout(resolve,25));
  }
}
const playing=()=>until(()=>!audio.paused&&!loadingAudio&&audio.currentTime>.05,'playing');
const swapped=()=>until(()=>!pendingSwap,'row settled');
const original=api,opens=[],messages=[],errors=[],events=[];
const clip={preview:'https://fixture.deezer.com/clip.wav',source:'Fixture'};
window.addEventListener('securitypolicyviolation',e=>errors.push(e.violatedDirective+': '+e.blockedURI));
audio.addEventListener('error',()=>errors.push(audio.error?.message));
window.addEventListener('message',e=>{if(e.origin===embedOrigin)messages.push(e.data.received);});
window.addEventListener('error',e=>{if(e.message)errors.push(e.message);});
window.addEventListener('unhandledrejection',e=>errors.push(String(e.reason)));
let delayed=false,release,abortTest=false,abortRequest;
let findRequest=null;
api=async function(action,data,...rest) {
  events.push(action);
  if(action==='searchArtists')return ['Orion','Orion Ensemble'];
  if(action==='find'){
    findRequest=structuredClone(data);
    return {result:state.current,history:state.history};
  }
  if(action==='openRelease')return;
  if(action==='spotify'){opens.push({key:data.key,paused:audio.paused});return;}
  if(abortTest&&action==='replace')return new Promise((_,reject)=>abortRequest=reject);
  if(abortTest&&action==='cancel'){abortRequest(new Error('Отменено'));return;}
  if(action==='preview'){
    if(delayed)await new Promise(resolve=>release=resolve);
    return clip;
  }
  return original(action,data,...rest);
};
const row3='[data-idx="2"] ',row4='[data-idx="3"] ';
const first=state.current.tracks[2];
function checkSearchStats(){
  const prior=archived;
  try{
    const analysis={artists:1,withAudio:6,withGenres:1,cyrillic:5,ratings:7,artistQueries:1,artistMatches:1,
      returned:10,finalAudio:8,comparedAudio:16,deep:true,filteredLibrary:11,hideLibrary:true,
      artistSources:[{name:'Orion',localTracks:6,recommendations:12,share:1}]};
    archived={...state.current,found:1,used:6,basis:6,pool:65,label:'Исполнитель · Orion',analysis};
    resultInfo();
    check(!modal.innerText.includes('найдено дополнительно')&&!modal.innerText.includes('Пропущено по истории'),'legacy analysis');
    closeDialog();
    Object.assign(analysis,{expandedPool:60,filteredRatings:4,filteredHistory:25});
    resultInfo();
    const stats=Object.fromEntries($$('.stat-line',modal).map(line=>[$('span',line).textContent,$('b',line).textContent]));
    check(stats['Из них найдено дополнительно']==='60'&&stats['Оценены или скрыты']==='4'&&
      stats['Пропущено по истории']==='25'&&stats['Кандидатов после первого отбора']==='65','station expansion counts');
    const body=$('.dialog-body',modal);
    body.scrollTop=body.scrollHeight;
    check(body.scrollWidth<=body.clientWidth+1&&modal.innerText.includes('радио Deezer'),'expanded station help and layout');
    return 'OK: search exclusions, expanded pool and legacy stats';
  }finally{archived=prior;}
}
function typeArtist(text){
  const input=$('#artistQuery');
  input.value=text;input.dispatchEvent(new Event('input',{bubbles:true}));
}
async function chooseOneArtist(){
  click('[data-action=artists]');
  const actions=()=>['applyFind','applyOptions','savePreset'].map(key=>$(`dialog [data-action=${key}]`));
  click('[data-strategy=intersection]');
  check(actions().every(b=>b.disabled),'empty artist selection must stay disabled');
  click('.artist-item');
  check(draft.artists.length===1&&actions().every(b=>!b.disabled),'one artist must enable search, apply and preset in intersection');
  for(const mode of ['blend','discovery','catalog','intersection']){
    click(`[data-strategy=${mode}]`);
    check(draft.artistMode===mode&&actions().every(b=>!b.disabled)&&$('[data-action=weights]').hidden,'solo '+mode);
  }
  typeArtist('Orion');click('[data-action=lookupArtist]');
  await until(()=>$$('.artist-item').length===2,'catalog suggestions');
  click('.artist-item');
  check(draft.artists.length===2&&draft.artistMode==='intersection'&&!$('[data-action=weights]').hidden,'two-artist intersection');
  click('#artistChips button');
  check(draft.artists.join()==='Orion'&&draft.weights.length===1&&actions().every(b=>!b.disabled),'return to one catalog artist');
  check($('#artistQuery').value===''&&$('#strategyHint').innerText.includes('одному')&&modal.scrollWidth<=modal.clientWidth,'solo hint and layout');
  return 'OK: one artist in all four modes, 1 → 2 → 1, local and catalog selection';
}
async function submitOneArtist(){
  const previous=structuredClone(state.settings);
  click('[data-action=savePreset]');
  const name=$('#presetName');name.value='Solo';name.dispatchEvent(new Event('input'));
  click('[data-action=confirmPreset]');
  await until(()=>$('#artistQuery')&&state.presets.length===1,'saved solo preset');
  closeDialog();click('[data-action=presets]');click('[data-action=loadPreset]');
  check(draft.artistMode==='intersection'&&draft.artists.join()==='Orion','reload solo preset');
  click('[data-action=applyFind]');
  await until(()=>!busy&&!modal.open&&findRequest?.artists.join()==='Orion','submit solo preset');
  check(findRequest.mode==='artists'&&findRequest.weights.length===1,'single search request');
  state.presets=await original('preset',{name:'Solo'});
  click('[data-action=artists]');click('[data-action=clearArtists]');
  typeArtist('Loc');
  check($('[data-action=applyFind]').disabled,'partial suggestion must not be selected silently');
  typeArtist('Local');click('[data-action=applyFind]');
  await until(()=>!busy&&!modal.open&&findRequest?.artists.join()==='Local','direct exact name');
  click('[data-action=artists]');click('[data-action=clearArtists]');
  typeArtist('Orion');click('[data-action=lookupArtist]');
  await until(()=>$$('.artist-item').length===2,'catalog exact name');
  click('[data-action=applyOptions]');
  check(!modal.open&&options.artists.join()==='Orion','apply exact catalog name without adding other suggestions');
  state.settings=previous;options=structuredClone(previous);findRequest=null;go('home');hideToast();
  return 'OK: apply, submit, reopen a solo preset and accept exact names only';
}
const fixture=state,likesButton='header [data-action=likesSearch]';
function checkLikesForm(count){
  const favorites=$('[data-mode=likes].chosen'),artists=$('[data-mode=artists]'),body=$('.dialog-body');
  check(modal.open&&draft.mode==='likes'&&favorites?.textContent==='По избранному','favorites mode selected');
  check(favorites.offsetTop===artists.offsetTop&&favorites.offsetLeft>=artists.offsetLeft+artists.offsetWidth,'modes side by side');
  check([modal,body,favorites,artists,$('.dialog-footer')].every(el=>el.scrollWidth<=el.clientWidth+1),'favorites form width');
  check($('.mode-grid+.mini+.mini').getBoundingClientRect().bottom<=body.getBoundingClientRect().bottom,'favorites notice visible without scrolling');
  check($('.dialog-footer').getBoundingClientRect().bottom<=innerHeight,'favorites actions visible');
  const text=body.innerText;
  check(text.includes('музыкальные каталоги')&&text.includes('ID')&&text.includes('Оценки остаются на компьютере'),'local ratings notice');
  check(count?text.includes('В избранном: '+amount(count))&&text.includes('с сердцем'):text.includes('Нажми на сердце'),'current favorites or empty hint');
  for(const key of ['applyFind','applyOptions','savePreset'])
    check($(`dialog [data-action=${key}]`).disabled===!count,'favorites availability: '+key);
}
async function chooseLikes(){
  // Community can have artist recommendations and votes before the first import.
  init({...fixture,songs:[],current:null,history:[]});
  check($('.welcome'),'first launch without imports');
  click('[data-action=artists]');click('[data-action=allModes]');click('[data-mode=likes]');
  checkLikesForm(0);
  click('[data-mode=artists]');click('[data-action=allModes]');checkLikesForm(0);closeDialog();
  click('[data-page=likes]');
  check(!$(likesButton)&&main.innerText.includes('Нажми на сердце'),'empty favorites page');
  init({...fixture,songs:[],settings:{...fixture.settings,mode:'artists',artists:['Orion'],weights:[50],selected:['old'],reference:first}});
  click(row3+'[data-action=like]');
  await until(()=>likes().length===1,'first heart');
  click('[data-action=artists]');click('[data-action=allModes]');checkLikesForm(1);closeDialog();
  click('[data-page=likes]');
  check($(likesButton)?.textContent==='Подобрать по избранному'&&displayed[0].key===first.key,'favorites shortcut');
  check([main,$('header h1'),$(likesButton),$('.section-head h2')].every(el=>el.scrollWidth<=el.clientWidth+1),'favorites page width');
  return 'OK: first launch, empty hint, artist picker and favorites without imports';
}
async function configureLikes(){
  click(likesButton);checkLikesForm(1);
  $('#count').value=30;$('#count').dispatchEvent(new Event('change',{bubbles:true}));
  click('#deep');
  click('[data-mode=artists]');click('[data-action=allModes]');checkLikesForm(1);
  check(draft.deep&&draft.count===30&&options.mode==='artists','keep search settings in draft');
  await Promise.all(modal.getAnimations().map(a=>a.finished));
  return 'OK: favorites layout and search controls';
}
async function submitLikes(){
  click('[data-action=savePreset]');
  const name=$('#presetName');name.value='С сердцем';name.dispatchEvent(new Event('input'));
  click('[data-action=confirmPreset]');
  await until(()=>$('[data-mode=likes].chosen')&&state.presets.length===1,'favorites preset saved');
  const saved=state.presets[0].options;
  check(saved.mode==='likes'&&!saved.selected.length&&!saved.reference,'dynamic favorites preset');
  click('[data-action=applyFind]');
  await until(()=>!busy&&!modal.open&&findRequest?.mode==='likes','favorites search');
  check(!state.songs.length&&findRequest.deep&&findRequest.count===30&&!findRequest.selected.length&&!findRequest.reference,'no import or old selection in request');
  const label=$('.hero .glass span');
  check($('.hero').innerText.includes('В избранном: 1 трек')&&label.scrollWidth<=label.clientWidth+1,'favorites hero');
  findRequest=null;
  click('[data-page=likes]');click('.song-row .cover-btn');await playing();
  click('.song-row [data-action=like]');
  await until(()=>!likes().length,'last heart removed');
  check(!$(likesButton)&&!displayed.length&&main.innerText.includes('Нажми на сердце'),'last heart refreshes page');
  click('#player [data-action=like]');await until(()=>$(likesButton),'player restores first heart');
  click('[data-page=home]');
  click('#player [data-action=like]');await until(()=>!likes().length,'player removes last heart');
  check($('[data-action=find]').disabled&&$('.hero').innerText.includes('Нажми на сердце'),'empty home search');
  click('#player [data-action=stop]');
  init({...state,votes:[{track:first,value:2},{track:displayed[3],value:-1}]});
  check(options.mode==='likes'&&$('[data-action=find]').disabled,'saved mode with only negative and familiar votes');
  await find();checkLikesForm(0);closeDialog();
  click('[data-action=presets]');
  check($('[data-action=loadPreset]').innerText.includes('По избранному'),'favorites preset label');
  click('[data-action=loadPreset]');checkLikesForm(0);
  $('[data-action=applyFind]').click();
  check(!findRequest&&!busy,'empty search must not reach the bridge');
  closeDialog();
  click(row4+'[data-action=like]');await until(()=>likes().length===1,'different favorite');
  click(row3+'[data-action=like]');await until(()=>likes().length===2,'second favorite');
  init({...state,current:null,history:[],settings:fixture.settings});
  check(!$('.welcome')&&$('.hero').innerText.includes('В избранном: 2 трека'),'old library settings without imports');
  click('[data-action=presets]');click('[data-action=loadPreset]');checkLikesForm(2);
  click('[data-action=applyFind]');
  await until(()=>!busy&&!modal.open&&findRequest?.mode==='likes','rerun favorites preset');
  check(findRequest.deep&&findRequest.count===30&&!findRequest.selected.length,'preserved preset settings');
  await original('preset',{name:'С сердцем'});
  for(const track of likes())await original('vote',{track,value:0,reasons:[]});
  init(fixture);findRequest=null;
  check(!errors.length,errors.join(', '));
  return 'OK: submit favorites, remove last heart, reload preset with current votes';
}
async function checkNotification(){
  await until(()=>!$('#updateBadge').hidden&&$('#toast.shown [data-action=showUpdates]'),'release notification');
  click('[data-action=showUpdates]');
  check($('#autoUpdates').checked&&$('#updateStatus').innerText.includes('2.10.0')&&!$('#updateHelp').hidden,'available release');
  click('[data-action=openRelease]');
  check(events.includes('openRelease')&&$('#updates').innerText.includes(state.version),'release button and app version');
  return 'OK: update notification, settings, release button';
}
async function disableUpdates(){
  click('#autoUpdates');await until(()=>!savingUpdates,'saving opt out');
  check(!state.autoUpdates&&$('#updateBadge').hidden&&$('[data-action=openRelease]').hidden,'dismiss update');
  click('[data-page=home]');
  return 'OK: disabled update checks';
}
async function checkOptOut(){
  click('[data-page=settings]');
  check(!state.autoUpdates&&!$('#autoUpdates').checked&&$('#updateBadge').hidden&&!updateRequest,'opt out on restart');
  check(!$('#toast.shown')&&main.scrollWidth<=main.clientWidth+1,'disabled, compact settings');
  return 'OK: no startup check after restart';
}
async function checkManual(){
  click('[data-action=checkUpdates]');await until(()=>!updateRequest,'manual check');
  check(!$('#autoUpdates').checked&&$('#updateStatus').innerText.includes('2.10.0')&&!$('[data-action=openRelease]').hidden,'manual check');
  check(main.scrollWidth<=main.clientWidth+1&&$('#updateHelp').getBoundingClientRect().bottom<main.clientHeight,'compact update layout');
  click('#autoUpdates');await until(()=>!savingUpdates&&!updateRequest,'enable');
  check(state.autoUpdates&&updateResult.cached,'toggle back on reuses daily cache');
  const recent=updateResult;
  updateResult={available:false,checkedAt:Date.now()/1000};
  await checkWhileOpen();
  check(!updateResult.available,'long-running window respects a recent check');
  updateResult.checkedAt-=86401;
  await checkWhileOpen();
  check(updateResult.available&&updateResult.cached&&updateResult.latest===recent.latest,'long-running window checks for new releases');
  await disableUpdates();
  return 'OK: manual check while disabled and re-enabling';
}
async function checkPlayer(){
  click(row3+'.cover-btn');
  check(events.includes('preview'),'missing preview call');
  await playing();
  const mute='#player [data-action=mute]';
  const slide=percent=>{
    const slider=$('#volume');
    slider.value=percent;slider.dispatchEvent(new Event('input',{bubbles:true}));
  };
  check($('#volume').value==='20'&&!audio.muted&&Math.abs(audio.volume-.04)<1e-6,'quiet preview default');
  slide(100);check(audio.volume===1,'full preview volume');
  slide(0);check(audio.volume===0&&audio.muted,'silent at zero');
  click(mute);check(!audio.muted&&$('#volume').value==='20'&&Math.abs(audio.volume-.04)<1e-6,'unmute from zero');
  click(mute);check(audio.muted&&$('#volume').value==='20','mute keeps slider position');
  slide(7);check(!audio.muted&&Math.abs(audio.volume-.0049)<1e-6,'fine volume control unmutes');
  check($('#volume').title.includes('7%')&&$('#volume').getAttribute('aria-valuetext')==='7%','volume percentage');
  click(mute);
  const start=audio.currentTime;
  click(row4+'.spotify');
  check(opens[0].paused&&opens[0].key===displayed[3].key&&currentSong===first&&audio.currentTime>=start,'Spotify row');
  const pausedAt=audio.currentTime;
  click('#player .spotify');
  check(audio.paused&&audio.currentTime===pausedAt,'already paused');
  click('#player [data-action=togglePlay]');
  await until(()=>audio.currentTime>pausedAt+.05,'resume without reset');
  click(row3+'.show-name');click('dialog [data-action=spotify]');
  check(audio.paused&&opens.at(-1).key===first.key,'details');
  click('dialog [data-action=close]');
  delayed=true;click(row4+'.cover-btn');click('#player .spotify');
  check(holdPlayback&&!loadingAudio&&audio.paused,'pending preview cancelled');
  delayed=false;release();await new Promise(resolve=>setTimeout(resolve,90));
  check(!audio.src&&audio.paused,'late result ignored');
  click('#player [data-action=togglePlay]');await playing();
  check(audio.muted&&$('#volume').value==='7','mute and volume survive track change');
  click('[data-action=spotifyExport]');
  check(audio.paused&&modal.open,'Spotify export button');closeDialog();
  useExternal(currentSong);
  await until(()=>messages.includes('load_complete_ack'),'isolated Spotify embed ready');
  messages.length=0;click('#player .spotify');
  await until(()=>messages.includes('pause'),'embedded pause');
  check(opens.every(r=>r.paused),'open called before pausing');
  click('#player [data-action=stop]');
  click('[data-page=library]');click('.song-row .cover-btn');await playing();
  click('.song-row .spotify');
  check(holdPlayback&&audio.paused&&opens.at(-1).key===displayed[0].key,'library Spotify search');
  click('#player [data-action=stop]');click('[data-page=home]');
  return 'OK: Spotify, pause, resume, late preview and isolated embed';
}
async function checkSwap(){
  click(row3+'.cover-btn');await playing();
  $(row3).scrollIntoView({block:'center'});
  const other=$(row4),pos=main.scrollTop,t=audio.currentTime;
  abortTest=true;
  click(row3+'[data-action=replace]');click('.swap-cancel');await swapped();
  check(displayed[2]===first&&!$('.swapping')&&!audio.paused&&!modal.open,'cancel keeps the row and clip');
  abortTest=false;
  click(row3+'[data-action=replace]');
  check(!modal.open&&$(row3).classList.contains('swapping')&&$('.swap-cancel'),'inline progress');
  await swapped();
  check($(row4)===other&&main.scrollTop===pos,'other rows and scroll position');
  check(currentSong===first&&!audio.paused&&audio.currentTime>=t,'playing song interrupted');
  check(displayed[2].key!==first.key&&queue[playingIndex+1].key===displayed[2].key,'new song next');
  check($(row3).classList.contains('swap-arrival')&&$('#player .restore-song')&&$('#toast .restore-song'),'highlight and restore buttons');
  check(reduceMotion.matches||$(row3).getAnimations({subtree:true}).length>0,'animation');
  return 'OK: animation, stable rows, preserved playback and queue';
}
async function checkUndo(){
  click('#toast .restore-song');await swapped();
  check(displayed[2].key===first.key&&currentSong===first&&!audio.paused&&queue.length===12&&$('.playing')===$(row3),'undo current');
  click(row3+'.show-name');click('dialog [data-action=replace]');await swapped();
  const replacement=displayed[2];
  audio.currentTime=audio.duration-.08;
  await until(()=>currentSong.key===replacement.key,'replacement after end of clip');await playing();
  check(currentSong.key===replacement.key,'next song');
  click('#player [data-action=back]');await playing();
  check(currentSong.key===first.key,'previous song');
  click('#player [data-action=next]');await playing();
  click('#player .spotify');
  const time=audio.currentTime;
  click(row4+'[data-action=replace]');await swapped();
  check(audio.paused&&currentSong.key===replacement.key&&audio.currentTime===time,'paused position preserved');
  check(queue[playingIndex+1].key===displayed[3].key,'another song replaced in the queue');
  click('[data-action=replacements]');
  check($$('.prior-song').length===3&&state.history.length===1,'history');
  click('.prior-song .spotify');
  check(opens.at(-1).key===state.current.replaced[0].track.key,'open previous song in Spotify');
  check(!errors.length,errors.join(', '));
  return 'OK: undo, older variants, next/previous queue and paused position';
}
async function afterRestart(){
  check(state.current.replaced.length===3&&state.history.length===1,'restart');
  click('[data-page=history]');click('[data-run]');
  await until(()=>!!archived,'archived run');
  click('[data-action=replacements]');
  check($$('.prior-song').length===3&&!$('dialog .restore-song'),'archived alternatives are read-only');
  click('.prior-song .spotify');
  check(opens.at(-1).key===archived.replaced[0].track.key,'archived Spotify link');
  closeDialog();click('[data-page=home]');
  click('[data-action=replacements]');
  click('.prior-song:last-child .cover-btn');await playing();
  check(audio.muted&&$('#volume').value==='7'&&player.scrollWidth<=player.clientWidth+1,'muted volume on restart and compact player');
  click('#player [data-action=mute]');
  check(!audio.muted&&Math.abs(audio.volume-.0049)<1e-6,'unmute at saved volume');
  check($('#player .restore-song'),'restore from player');
  click('#player .restore-song');await swapped();
  check(displayed[2].key===currentSong.key&&!audio.paused&&!$('#player .restore-song')&&queue.length===12,'restore on restart');
  order='artist';recoRows();
  const originalKeys=displayed.map(t=>t.key);
  click('.song-row [data-action=replace]');await swapped();
  const aligned=()=>$$('.song-row').every((el,i)=>+el.dataset.idx===i&&$('.name strong',el).textContent===displayed[i].title);
  check(aligned()&&displayed.every((t,i,a)=>!i||a[i-1].artist.localeCompare(t.artist,'ru')<=0),'sorted match');
  click('#toast .restore-song');await swapped();
  check(aligned()&&displayed.every((t,i)=>t.key===originalKeys[i]),'sorted restore');
  order='smart';filter=94;recoRows();
  click('.song-row [data-action=replace]');await swapped();
  check(!displayed.length&&$('#toast [data-action=showSwap]'),'hidden by filter');
  click('#toast [data-action=showSwap]');
  check(!filter&&displayed.length===12&&aligned(),'reveal hidden choice');
  click('[data-action=replacements]');click('.prior-song .restore-song');await swapped();
  check(aligned()&&displayed[0].score===94,'history undo');
  click(row3+'[data-action=replace]');await swapped();
  $(row3).scrollIntoView({block:'center'});
  check(queue[playingIndex+1]?.key===displayed[2].key,'keep the queue after restoring from history');
  check(!errors.length&&main.scrollWidth<=main.clientWidth+1,'compact layout '+errors.join(', '));
  return 'OK: restart, restore, sorting, filters and compact layout';
}
async function checkReducedMotion(){
  await until(()=>reduceMotion.matches,'motion preference');
  click('#player .restore-song');await swapped();
  check(currentSong.key===displayed[2].key&&!audio.paused&&!$(row3).getAnimations({subtree:true}).length,'reduced motion');
  return 'OK: reduced motion';
}
state.appName+' '+state.version
