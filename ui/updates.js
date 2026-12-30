'use strict';

let updateResult=null, updateRequest=null, savingUpdates=false, updateError='';
let updateSession;
const canInstallUpdate=()=>updateResult?.available&&updateResult.installable===true;
const canAutoInstall=()=>canInstallUpdate()&&state.autoUpdates&&state.autoInstall&&!updateSession.skipAuto&&
  updateSession.later!==updateResult.latest&&updateSession.attempted!==updateResult.latest;
const restartCaption='После установки TrackMatch перезапустится.';
const updateDelay=8;

// Imports replace state, but the update belongs to this edition and installed version.
function updateProfile(){
  state.autoUpdates??=true;
  state.autoInstall=state.autoUpdates&&state.autoInstall===true;
  if(!updateSession||updateSession.profile!==state.profile||updateSession.version!==state.version)resetUpdates();
  return updateSession;
}
function resetUpdates(){
  clearTimeout(updateSession?.timer);
  updateSession={profile:state.profile,version:state.version};
  updateRequest=updateResult=null;
  savingUpdates=false;
  updateError='';
  if($('#toast [data-action=showUpdates]'))hideToast();
  paintUpdates();
}

function updateBadge(){
  updateProfile();
  return `<small id="updateBadge" role="img" aria-label="Доступно обновление" title="Доступно обновление"
    ${updateResult?.available?'':'hidden'}>${icon('download',15)}</small>`;
}
function releaseHelp(){
  return state.profile==='TrackMatch-Community'?
    'Для ручной установки закрой TrackMatch и распакуй ZIP в отдельную папку. Медиатека сохранится.':
    'На GitHub опубликована Community с отдельной медиатекой. Чтобы сохранить личный профиль, обновляй TrackMatch из приложения.';
}
function updateSettings(){
  return `<section id="updates">
    <div class="update-heading"><h2>Обновления</h2><span>${esc(state.appName)} ${esc(state.version)}</span></div>
    <label for="autoUpdates"><span>Проверять обновления автоматически
      <small>При запуске и во время работы, не чаще раза в сутки.</small></span>
      <input type="checkbox" role="switch" class="switch" id="autoUpdates"></label>
    <label for="autoInstall"><span>Устанавливать автоматически
      <small id="updateRestart"></small></span>
      <input type="checkbox" role="switch" class="switch" id="autoInstall"></label>
    <div class="update-actions">
      ${action('checkUpdates',icon('repeat',16)+'Проверить сейчас','button secondary')}
      <div id="updateStatus" role="status" aria-live="polite"></div>
      ${action('installUpdate',icon('download',16)+'Обновить','button primary','aria-describedby="updateRestart" hidden')}
      ${action('openRelease','Открыть на GitHub'+icon('outside',15),'link','hidden')}
    </div>
    <small id="updateHelp" hidden>${releaseHelp()}</small>
  </section>`;
}
function paintUpdates(){
  const found=!!updateResult?.available;
  const installable=!!canInstallUpdate();
  const locked=!!updateRequest||savingUpdates||!!updateSession.installing;
  const title=found?`Доступна версия ${updateResult.latest}`:'';
  const badge=$('#updateBadge');
  if(badge)badge.hidden=!found;
  const banner=$('#updateBanner');
  banner.hidden=!installable||updateSession.later===updateResult.latest||!!updateSession.installing;
  $('#updateTitle').textContent=installable?title:'';
  for(const button of $$('button',banner))button.disabled=locked;
  if(!locked&&canAutoInstall()){
    if(!updateSession.timer)updateTick();
  }else{
    clearTimeout(updateSession.timer);
    updateSession.timer=updateSession.seconds=null;
    $('#updateCaption').textContent=restartCaption;
  }
  const toggle=$('#autoUpdates');
  if(!toggle)return;
  toggle.checked=state.autoUpdates;
  toggle.disabled=savingUpdates||!!updateSession.installing;
  const auto=$('#autoInstall');
  auto.checked=state.autoInstall;
  auto.disabled=toggle.disabled||!state.autoUpdates;
  $('#updateRestart').textContent=(state.autoUpdates?'Автоустановку можно отложить. ':'Сначала включи автопроверку. ')+restartCaption;
  const button=$('#updates [data-action=checkUpdates]');
  button.disabled=locked;
  button.classList.toggle('checking',!!updateRequest);
  const install=$('#updates [data-action=installUpdate]');
  install.hidden=!installable;
  install.disabled=locked;
  const status=$('#updateStatus');
  let text=state.autoUpdates?'':'Автопроверка отключена';
  if(updateRequest)text='Проверяю обновления…';
  else if(updateError)text=updateError;
  else if(found&&!installable)text=`Версия ${updateResult.latest} · подпись не подтверждена`;
  else if(installable&&updateSession.later===updateResult.latest)text=`Установка ${updateResult.latest} отложена`;
  else if(found)text=title;
  else if(updateResult){
    const stamp=new Date(updateResult.checkedAt*1000).toLocaleString('ru-RU',{day:'numeric',month:'short',hour:'2-digit',minute:'2-digit'});
    text=`Обновлений нет · ${stamp}`;
  }
  status.textContent=text;
  status.className=updateError?'error':found?'available':'';
  const fallback=found&&!installable||updateSession.failed;
  $('#updateHelp').hidden=$('#updates [data-action=openRelease]').hidden=!fallback;
}
async function checkUpdates(manual=false){
  const session=updateProfile();
  if(!manual&&!session.notified&&typeof state.updateNotice==='string'&&state.updateNotice.trim()){
    session.notified=session.skipAuto=true;
    toast(state.updateNotice);
  }
  if(updateRequest||savingUpdates||session.installing||(!manual&&!state.autoUpdates))return;
  const request=updateRequest={manual};
  updateError='';
  session.failed=false;
  paintUpdates();
  try{
    const result=await api('checkUpdates',{manual});
    if(request!==updateRequest||!result)return;
    if(result.error){updateResult=null;updateError=result.error;session.failed=true;return;}
    updateResult=result;
    if(!manual&&result.available&&!canInstallUpdate()&&!result.cached&&page!=='settings'&&!modal.open&&!busy&&!$('#toast.shown')){
      toast(`Доступна версия ${result.latest}`,action('showUpdates','Подробнее','link'));
    }
  }catch(e){
    if(request===updateRequest&&e.message!=='Отменено'){
      updateResult=null;
      updateError='Не удалось проверить обновления. Попробуй позже.';
      session.failed=true;
    }
  }finally{
    if(request===updateRequest){updateRequest=null;paintUpdates();}
  }
}
function setAutoUpdates(enabled){return saveUpdateSetting('autoUpdates',enabled);}
function setAutoInstall(enabled){return saveUpdateSetting('autoInstall',enabled);}
async function saveUpdateSetting(key,enabled){
  const session=updateProfile(),checks=key==='autoUpdates';
  if(savingUpdates||busy||session.installing||(!checks&&!state.autoUpdates))return;
  const previous={autoUpdates:state.autoUpdates,autoInstall:state.autoInstall};
  savingUpdates=true;
  if(!session.failed)updateError='';
  state[key]=enabled;
  if(checks&&!enabled){
    state.autoInstall=false;
    if(!updateRequest?.manual)updateRequest=null;
  }
  paintUpdates();
  try{
    const saved=await api(checks?'setAutoUpdates':'setAutoInstall',{enabled});
    if(session!==updateSession)return;
    state[key]=saved===true;
    if(checks&&!state.autoUpdates){
      state.autoInstall=false;
      if(!updateRequest?.manual)resetUpdates();
    }else if(!checks&&state.autoInstall){
      session.later=session.attempted=null;
      session.skipAuto=false;
    }
  }catch{
    if(session!==updateSession)return;
    Object.assign(state,previous);
    session.skipAuto=true;
    updateError='Не удалось сохранить настройку. Попробуй ещё раз.';
  }finally{
    if(session===updateSession){savingUpdates=false;paintUpdates();}
  }
  if(enabled&&state[key]&&(checks||!updateResult))await checkUpdates(false);
}

function updateBlocked(automatic){
  if(busy||modal.open||pendingSwap||pending.size)return 'Дождись завершения текущей операции.';
  if($('iframe',player))return 'Перед обновлением закрой плеер Spotify.';
  if(!audio.paused)return 'Перед обновлением поставь музыку на паузу.';
  if(loadingAudio||audio.networkState===audio.NETWORK_LOADING)return 'Дождись загрузки фрагмента или закрой плеер.';
  if(automatic&&(stagedText||linkDraft))return 'Перед обновлением заверши импорт.';
  if(automatic&&(document.hidden||$('#toast.shown.with-actions')||page==='library'&&(query||chosen.size)||
      document.activeElement?.matches('textarea,input[type=search],input[type=text],[contenteditable=true]')))
    return 'Автоустановка отложена.';
  return '';
}
// Count only visible, idle seconds. Give the full warning again after any interruption.
function updateTick(){
  const session=updateProfile();
  session.timer=null;
  if(!canAutoInstall()||$('#updateBanner').hidden)return;
  const reason=updateBlocked(true);
  session.seconds=reason?null:session.seconds==null?updateDelay:session.seconds-1;
  if(session.seconds===0){installUpdate(true);return;}
  const caption=reason?`${reason} ${restartCaption}`:
    `Установка через ${session.seconds} с. Затем TrackMatch перезапустится.`;
  if($('#updateCaption').textContent!==caption)$('#updateCaption').textContent=caption;
  session.timer=setTimeout(updateTick,1000);
}
async function installUpdate(automatic=false){
  const session=updateProfile();
  if(!canInstallUpdate()||updateRequest||savingUpdates||session.installing)return;
  if(automatic&&!canAutoInstall())return;
  const reason=updateBlocked(automatic);
  if(reason){
    if(!automatic&&!modal.open&&!busy)toast(reason);
    return;
  }
  const version=updateResult.latest;
  session.installing='download';
  session.attempted=version;
  session.failed=false;
  updateError='';
  paintUpdates();
  loading(`Обновление TrackMatch ${version}`,'Проверяю выпуск и готовлю загрузку…');
  $('#status').setAttribute('role','status');
  try{
    const ready=await api('installUpdate',{version,automatic});
    if(session!==updateSession)return;
    if(ready!==true)throw new Error('Не удалось подготовить обновление.');
    session.installing='restart';
    $('#status').textContent='Перезапускаю TrackMatch…';
    $('[data-action=cancel]',modal).disabled=true;
  }catch(e){
    if(session!==updateSession)return;
    session.installing=null;
    busy=false;
    if(e.message==='Отменено'){
      session.later=version;
      closeDialog();
      toast('Обновление отменено. Установить его можно в настройках.');
    }else{
      session.failed=true;
      updateError=e.message||'Не удалось установить обновление.';
      dialog('Не удалось обновить TrackMatch',`<p class="update-error">${esc(updateError)}</p><p class="mini">${releaseHelp()}</p>`,
        action('openRelease','Открыть на GitHub'+icon('outside',15),'link')+action('close','Закрыть','button secondary'));
    }
    paintUpdates();
  }
}

document.addEventListener('change',e=>{
  if(e.target.matches('#updates #autoInstall:enabled'))setAutoInstall(e.target.checked);
});
document.addEventListener('click',e=>{
  const button=e.target.closest('#updateBanner button,#updates [data-action=installUpdate]');
  if(!button||button.disabled||button.closest('[hidden]')||busy||modal.open)return;
  if(button.dataset.action==='installUpdate')installUpdate(false);
  if(button.dataset.action==='laterUpdate'&&canInstallUpdate()){
    updateSession.later=updateResult.latest;
    paintUpdates();
    toast('Обновление отложено до следующего запуска. Установить его можно в настройках.');
  }
});
document.getElementById('updateBanner').addEventListener('keydown',e=>{
  if(e.code==='Space')e.stopPropagation();
});
document.addEventListener('visibilitychange',()=>{
  if(document.hidden&&updateSession)updateSession.seconds=null;
});
document.getElementById('modal').addEventListener('cancel',e=>{
  if(updateSession?.installing==='restart'){e.preventDefault();e.stopImmediatePropagation();}
});
