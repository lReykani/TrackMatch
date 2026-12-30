'use strict';

async function checkUpdateInstall(){
  check(!busy&&!pendingSwap&&!pending.size&&!savingUpdates&&!updateRequest&&!updateSession.timer,'update test needs an idle bridge');
  const previous={api,state,page,viewed,linkDraft,stagedText,loadingAudio,toastTimer,
    updateSession,updateResult,updateError,updateRequest,savingUpdates};
  const content=[...main.childNodes],top=main.scrollTop,focus=document.activeElement;
  const dialogContent=[...modal.childNodes],opened=modal.open,dialogClass=modal.className;
  const oldToast=$('#toast'),testToast=oldToast.cloneNode(false);
  const frame=document.createElement('iframe'),marker=Symbol();
  const paused=Object.getOwnPropertyDescriptor(audio,'paused');
  const network=Object.getOwnPropertyDescriptor(audio,'networkState');
  const banner=$('#updateBanner'),now='#updateBanner [data-action=installUpdate]';
  const retry='#updates [data-action=installUpdate]',fallback='#updates [data-action=openRelease]';
  const installs=[],checks=[],unexpected=[];
  let latest='98.3.0',download,deny=false,finishCheck,delay=false,cancels=0;
  const change=async selector=>{
    click(selector);
    await until(()=>!savingUpdates&&!updateRequest,selector);
  };
  // Advance the displayed seconds without waiting through several whole countdowns.
  const tick=()=>{
    check(updateSession.timer,'expected an active countdown');
    clearTimeout(updateSession.timer);
    updateTick();
  };
  const deferred=reason=>{
    tick();
    check(updateSession.seconds===null&&installs.length===2,'should defer during '+reason);
  };
  const mockAudio=(key,value)=>Object.defineProperty(audio,key,{configurable:true,value});
  try{
    if(opened)modal.close();
    oldToast.replaceWith(testToast);
    toastTimer=undefined;
    testToast.className='';
    mockAudio('paused',true);
    mockAudio('networkState',audio.NETWORK_IDLE);
    loadingAudio=false;
    stagedText='';
    linkDraft=null;
    api=async(action,data)=>{
      if(action==='checkUpdates'){
        checks.push(data.manual);
        if(delay)await new Promise(resolve=>finishCheck=resolve);
        return {available:true,latest,installable:true,cached:!data.manual};
      }
      if(action==='setAutoUpdates')return data.enabled;
      if(action==='setAutoInstall'){
        if(deny)throw new Error('settings unavailable');
        return data.enabled;
      }
      if(action==='installUpdate'){
        installs.push(data);
        return new Promise((resolve,reject)=>download={resolve,reject});
      }
      if(action==='cancel'){cancels++;download.reject(new Error('Отменено'));return;}
      unexpected.push(action);
      throw new Error('Unexpected API: '+action);
    };
    state={...state,version:'98.2.0',autoUpdates:false,autoInstall:false,updateNotice:''};
    page='settings';
    main.innerHTML=settingsPage();
    main.scrollTop=0;
    await checkWhileOpen();
    await checkUpdates(false);
    check(!checks.length&&$('#autoInstall').disabled,'opt-out must prevent background requests');
    await change('#updates [data-action=checkUpdates]');
    check(checks.length===1&&checks[0]===true&&!$('#updateBadge').hidden,'manual check with opt-out');
    check(!banner.hidden&&$('#updateTitle').innerText==='Доступна версия '+latest&&!$(retry).hidden,'update actions');
    check($('#updateCaption').innerText.includes('перезапустится')&&$(fallback).hidden&&!updateSession.timer,'restart warning and no auto-install');
    check([banner,main,$('#updates')].every(el=>el.scrollWidth<=el.clientWidth+1)&&
      $(now).getBoundingClientRect().bottom<=main.getBoundingClientRect().top&&
      $(retry).getBoundingClientRect().bottom<=main.getBoundingClientRect().bottom,'update layout');
    mockAudio('paused',false);
    click(now);
    check(!busy&&!modal.open&&!installs.length,'manual install must not interrupt playback');
    mockAudio('paused',true);
    click(now);
    $(retry).click();
    check(busy&&modal.open&&$('#status')&&installs.length===1&&installs[0].version===latest&&installs[0].automatic===false,'single manual install');
    click('dialog [data-action=cancel]');
    await until(()=>!busy&&!modal.open,'cancel download');
    check(cancels===1&&!updateSession.timer&&!$(retry).hidden,'cancel and allow manual retry');
    click(retry);
    download.reject(new Error('Ошибка <b>установки</b>'));
    await until(()=>!busy&&modal.open,'failed install');
    check(!$(fallback).hidden&&$('dialog [data-action=openRelease]')&&modal.innerText.includes('<b>')&&!$('b',modal),'safe error and fallback');
    click('dialog [data-action=close]');

    latest='98.3.1';
    await change('#autoUpdates');
    check(updateResult.cached&&!banner.hidden&&!state.autoInstall&&$(fallback).hidden,'cached banner, separate consent');
    deny=true;
    await change('#autoInstall');
    check(!state.autoInstall&&!$('#autoInstall').checked&&!updateSession.timer,'rejected consent');
    deny=false;
    pendingSwap={searching:true};
    await change('#autoInstall');
    check(state.autoInstall&&!updateError&&checks.length===2,'opt in with known version');
    deferred('swap');
    pendingSwap=null;
    busy=true;deferred('busy');busy=false;
    dialog('Тест','');deferred('dialog');modal.close();
    loadingAudio=true;deferred('preview');loadingAudio=false;
    mockAudio('paused',false);deferred('audio');mockAudio('paused',true);
    mockAudio('networkState',audio.NETWORK_LOADING);deferred('audio load');mockAudio('networkState',audio.NETWORK_IDLE);
    frame.hidden=true;player.append(frame);deferred('Spotify iframe');frame.remove();
    pending.set(marker,{});deferred('bridge call');pending.delete(marker);
    stagedText='Черновик';deferred('unfinished import');stagedText='';
    tick();
    const seconds=updateSession.seconds;
    check(seconds>=5&&$('#updateCaption').innerText.includes(seconds+' с.'),'visible countdown after idle');
    tick();
    check(updateSession.seconds===seconds-1,'countdown advances');
    click('#updateBanner [data-action=laterUpdate]');
    await checkUpdates(false);
    check(banner.hidden&&!$('#updateBadge').hidden&&!updateSession.timer&&!$(retry).hidden,'postpone cached version');
    await change('#autoInstall');await change('#autoInstall');
    check(updateSession.seconds===seconds,'explicit opt-in restarts full warning');
    for(let i=0;i<seconds;i++)tick();
    check(installs.length===3&&installs[2].automatic===true&&installs[2].version===latest&&busy&&modal.open,'automatic download');
    download.reject(new Error('Загрузка прервана'));
    await until(()=>!busy&&modal.open,'failed automatic install');
    click('dialog [data-action=close]');
    await checkUpdates(false);
    check(!updateSession.timer&&!$(retry).hidden,'no automatic retry after failure');
    delay=true;
    const late=checkUpdates(false);
    await change('#autoUpdates');
    finishCheck();await late;delay=false;
    check(!state.autoInstall&&!updateResult&&banner.hidden&&!updateSession.timer,'ignore late reply after opt-out');

    const priorChecks=checks.length;
    state.updateNotice='TrackMatch обновлён';
    await checkUpdates(false);
    check(testToast.innerText===state.updateNotice&&checks.length===priorChecks,'local success notice after opt-out');
    state={...state,profile:'Fixture',autoUpdates:true,autoInstall:true,updateNotice:'Откат <b>версии</b>'};
    await checkUpdates(false);
    check(testToast.innerText===state.updateNotice&&!$('b',testToast)&&!updateSession.timer,'rollback notice suppresses repeat');
    state={...state,profile:previous.state.profile,updateNotice:''};
    await checkUpdates(false);
    check(updateSession.seconds===seconds&&!banner.hidden,'fresh profile and cached automatic update');
    resetUpdates();
    check(!updateSession.timer&&!updateResult&&banner.hidden&&$('#updateBadge').hidden,'clear update state and timer');
    await checkUpdates(false);
    for(let i=0;i<seconds;i++)tick();
    check(installs.length===4&&installs[3].automatic===true&&busy&&modal.open,'automatic install from cache');
    modal.dispatchEvent(new Event('cancel',{cancelable:true}));
    await until(()=>!busy&&!modal.open,'Escape cancels install');
    await checkUpdates(false);
    check(cancels===2&&!updateSession.timer&&installs.length===4,'no automatic cancel loop');
    await change('#autoInstall');await change('#autoInstall');
    for(let i=1;i<seconds;i++)tick();
    await until(()=>installs.length===5,'scheduled install after final real tick');
    download.resolve(true);
    await until(()=>$('dialog [data-action=cancel]')?.disabled,'restart handoff');
    check(busy&&modal.open&&$('#status').innerText.includes('Перезапускаю')&&!unexpected.length&&!errors.length,'restart guard '+unexpected+' '+errors);
    return 'OK: signed updates, opt-in, defer, cancel, retry, rollback and restart';
  }finally{
    clearTimeout(updateSession.timer);
    clearTimeout(toastTimer);
    pending.delete(marker);
    frame.remove();
    if(paused)Object.defineProperty(audio,'paused',paused);else delete audio.paused;
    if(network)Object.defineProperty(audio,'networkState',network);else delete audio.networkState;
    busy=false;
    pendingSwap=null;
    modal.close();
    modal.className=dialogClass;
    modal.replaceChildren(...dialogContent);
    testToast.replaceWith(oldToast);
    ({api,state,page,viewed,linkDraft,stagedText,loadingAudio,toastTimer,
      updateSession,updateResult,updateError,updateRequest,savingUpdates}=previous);
    main.replaceChildren(...content);
    paintUpdates();
    main.scrollTop=top;
    if(opened)modal.showModal();
    focus?.focus({preventScroll:true});
  }
}
