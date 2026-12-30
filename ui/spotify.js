'use strict';

function spotifySetup(){
  return `<ol class="steps">
    <li>Открой <button class="link" data-spotify="dashboard">Spotify Dashboard ${icon('outside',14)}</button> и выбери <b>Create app</b>. Владельцу приложения нужен Spotify Premium.</li>
    <li>Выбери <b>Web API</b>. Добавь этот адрес в <b>Redirect URIs</b> и сохрани настройки.
      <label class="field"><input readonly data-spotify="redirect" aria-label="Redirect URI" value="${esc(state.spotifyRedirect)}"></label></li>
    <li>Открой <b>Settings</b> приложения. Скопируй публичный <b>Client ID</b> и вставь его при экспорте. Никогда не вводи Client Secret.</li>
  </ol>`;
}

function spotifySettings(){
  const saved=state.spotifyClientId;
  return `<section><h2>Экспорт в Spotify</h2>
    <p>Можно создать закрытый плейлист из списка треков. Для каждого экспорта нужно подтвердить доступ в браузере.
    ${saved?`TrackMatch запомнил Client ID: …${esc(saved.slice(-6))}. Токены доступа не сохраняются.`:'Для первого экспорта понадобится Client ID твоего приложения Spotify. Владельцу приложения нужен Premium.'}</p>
    <div class="actions"><button class="link" data-spotify="setup">Как настроить экспорт</button>
    ${saved?`<button class="link danger" data-spotify="forget">${icon('trash',16)}Удалить Client ID</button>`:''}</div></section>`;
}

document.addEventListener('click',async e=>{
  const el=e.target.closest('[data-spotify]');
  if(!el||busy)return;
  try{
    switch(el.dataset.spotify){
      case 'redirect':el.select();break;
      case 'dashboard':await api('spotifyDashboard');break;
      case 'setup':dialog('Настройка Spotify',spotifySetup(),action('close','Понятно','button secondary'),'wide');break;
      case 'forget':
        await api('forgetSpotify');
        state.spotifyClientId='';
        if(el.isConnected)el.closest('section').outerHTML=spotifySettings();
        toast('Client ID удалён с этого компьютера');
        break;
    }
  }catch(error){showError(error);}
});

function spotifyExport(tracks=displayed){
  if(busy)return;
  const ids=tracks.map(t=>t.spotify).filter(id=>typeof id==='string'&&/^[a-zA-Z0-9]{22}$/.test(id));
  const missing=tracks.length-ids.length;
  const source=page==='library'?(chosen.size?'Отмеченные песни из текущего списка':'Весь текущий список медиатеки'):page==='likes'?'Избранное':'Текущая подборка';
  const summary=`<p>${source} · ${amount(tracks.length)}</p><div class="link-count">${icon('spotify',24)}<strong>С ID Spotify: ${fmt(ids.length)} из ${fmt(tracks.length)}</strong><span>Пропустим без ID: ${fmt(missing)}</span></div>`;
  if(!ids.length||ids.length>10000){
    const reason=!tracks.length?'В текущем списке нет треков для экспорта. Проверь выделение и фильтры.':!ids.length?'У этих треков нет ID Spotify. Выбери другой список или импортируй ссылки на треки.':
      'За один раз можно добавить до 10 000 треков. Сократи список с помощью фильтра.';
    dialog('Экспорт в Spotify',summary+`<p>${reason}</p>`,action('close','Понятно','button secondary'));
    return;
  }
  const defaultName='TrackMatch · '+new Date().toLocaleDateString('ru-RU');
  dialog('Новый плейлист в Spotify',`${summary}
    <label class="field">Название закрытого плейлиста<input id="spotifyName" maxlength="100" value="${esc(defaultName)}"></label>
    <label class="field">Публичный Client ID<input id="spotifyClientId" autocomplete="off" spellcheck="false" placeholder="Client ID из Spotify Dashboard" value="${esc(state.spotifyClientId)}"></label>
    <div class="error" role="alert" id="spotifyError"></div>
    <details class="artist-more"><summary>Где взять Client ID?</summary>${spotifySetup()}</details>
    <p class="mini">Вводи только Client ID. Client Secret не нужен. Владельцу приложения нужен Spotify Premium.</p>
    <p>В браузере разреши изменение закрытых плейлистов. Spotify получит название плейлиста и ID треков в текущем порядке, включая повторы. TrackMatch запомнит только Client ID.</p>`,
    action('close','Отмена','button secondary')+action('spotifyConfirm',icon('spotify',18)+'Войти и создать плейлист','button primary'),'wide');

  const client=$('#spotifyClientId'),title=$('#spotifyName'),error=$('#spotifyError');
  $('[data-action=spotifyConfirm]').onclick=async()=>{
    if(busy)return;
    const clientId=client.value.trim(),name=title.value.trim();
    if(!name||name.length>100||/[\u0000-\u001f\u007f-\u009f]/.test(name)){
      error.textContent='Введи название от 1 до 100 символов в одну строку.';title.focus();return;
    }
    if(!/^[a-fA-F0-9]{32}$/.test(clientId)){
      error.textContent='Вставь Client ID из Spotify Dashboard: 32 символа, цифры и буквы A–F.';client.focus();return;
    }
    pausePlayback();
    loading('Экспорт в Spotify','Открываю браузер…');
    try{
      const {id,added,warning}=await api('createPlaylist',{clientId,name,ids});
      busy=false;
      state.spotifyClientId=clientId;
      dialog(warning?'Экспорт не завершён':'Плейлист создан',`<h3>${esc(name)}</h3>
        <p>${warning?'Плейлист создан. ':''}Spotify подтвердил добавление: ${fmt(added)} из ${fmt(ids.length)}. Пропущено без ID: ${fmt(missing)}.</p>
        ${warning?`<div class="import-warning"><p>${esc(warning)} Проверь список в Spotify. При повторном экспорте появится новый плейлист.</p></div>`:''}`,
        action('close','Закрыть','button secondary')+action('spotifyOpen','Открыть в Spotify '+icon('outside',16),'button primary'));
      $('[data-action=spotifyOpen]').onclick=()=>{pausePlayback();api('openPlaylist',{id}).catch(showError);};
    }catch(e){showError(e);}
  };
  (client.value?title:client).focus({preventScroll:true});
}
