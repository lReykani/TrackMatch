'use strict';

(() => {
  const sources = {library:'Медиатека', plays:'Прослушивания', likes:'Избранное'};
  const metrics = [
    {key:'valence', title:'Настроение', labels:['Грустное','Нейтральное','Радостное']},
    {key:'energy', title:'Энергия', labels:['Спокойная','Средняя','Высокая']},
    {key:'tempo', title:'Темп', labels:['До 90 BPM','90–129 BPM','От 130 BPM']}
  ];
  const ratio = (n, total) => 100*n/total;
  const coverage = (n, total) => `<small>Треков с данными: ${fmt(n)} из ${fmt(total)}</small>`;
  const heading = (title, count) => `<h2>${title}${count ? `<span class="counter" title="Всего">${fmt(count)}</span>` : ''}</h2>`;
  const byName = new Intl.Collator('ru');
  const topFive = map => [...map.values()].sort((a,b) => b.value-a.value || byName.compare(a.name,b.name)).slice(0,5);

  // Credit each artist or tag once per track, even if several credits spell it differently.
  function countLabels(map, names, keyOf, weight) {
    const seen = new Set();
    for (const raw of names) {
      const name = raw?.trim();
      if (!name) continue;
      const key = keyOf(name);
      if (!key || seen.has(key)) continue;
      seen.add(key);
      if (!map.has(key)) map.set(key, {name, value:0});
      map.get(key).value += weight;
    }
    return seen.size > 0;
  }

  function profile(source) {
    const tracks = source==='likes' ? likes() : state.songs;
    const artists = new Map(), genres = new Map();
    const sound = metrics.map(m => ({...m, count:0, weight:0, sum:0, bins:[0,0,0]}));
    let total = 0, weight = 0, withArtists = 0, withGenres = 0, genreWeight = 0;
    for (const t of tracks) {
      if (!t || t.unidentified) continue;
      const w = source==='plays' ? t.plays : 1;
      if (!Number.isFinite(w) || w<=0) continue;
      total++;
      weight += w;
      const credits = [t.artist, ...(t.info?.guests || t.credits || [])];
      if (countLabels(artists, credits, artistKey, w)) withArtists++;
      const tags = source==='likes' ? t.tags : t.info?.genres;
      if (countLabels(genres, tags || [], s => s.toLowerCase(), w)) {
        withGenres++;
        genreWeight += w;
      }
      const audio = t.info?.audio || t.audio;
      if (!audio) continue;
      for (const m of sound) {
        const v = audio[m.key], bpm = m.key==='tempo';
        if (!Number.isFinite(v) || (bpm ? v<20 || v>350 : v<0 || v>1)) continue;
        const x = bpm ? v : v*100;
        // Match SoundFilters.Band after .NET's round-to-even at the two boundaries.
        const bin = bpm ? (Math.round(x)<90 ? 0 : Math.round(x)<130 ? 1 : 2)
                        : (x<=34.5 ? 0 : x<69.5 ? 1 : 2);
        m.bins[bin] += w;
        m.sum += w*x;
        m.weight += w;
        m.count++;
      }
    }
    return {source, total, weight, artists:topFive(artists), artistCount:artists.size, withArtists,
      genres:topFive(genres), genreCount:genres.size, withGenres, genreWeight, sound};
  }

  function overview() {
    const history = state.history.length;
    const runs = {one:'подборка', few:'подборки', many:'подборок'}[new Intl.PluralRules('ru').select(history)];
    const stat = (page, ico, title, text) => `<button class="taste-stat" data-page="${page}">
      <span>${icon(ico,17)}${title}${icon('right',14)}</span><strong>${text}</strong></button>`;
    const votes = [
      ['Нравится', 1, 'data-page="likes" title="Открыть избранное"', '#c9a2ff'],
      ['Не нравится', -1, 'data-action="blocked" title="Открыть скрытые треки"', '#ff91ad'],
      ['Уже знаю', 2, 'data-action="blocked" title="Открыть скрытые треки"', '#6dd3f8']
    ].map(([label, value, attr, color]) => ({label, attr, color, n:state.votes.filter(v => v.value===value).length}));
    const total = votes.reduce((n,v) => n+v.n, 0);
    let end = 0;
    const ring = total ? `conic-gradient(${votes.map(v => {
      const start = end;
      end += v.n;
      return `${v.color} ${ratio(start,total)}% ${ratio(end,total)}%`;
    }).join(',')})` : '#ffffff18';
    const legend = total ? votes.map(v => `<button ${v.attr} style="--dot:${v.color}">
      ${v.label}<b>${fmt(v.n)}</b>${icon('right',14)}</button>`).join('') :
      `<button class="taste-prompt" data-page="home">Оцени треки из подборки<small>Нажми на сердце, чтобы сохранить трек в избранном.</small></button>`;
    return `<section class="taste-overview" aria-label="Твоя музыка">
      ${stat('library','library','Медиатека',amount(state.songs.length))}
      ${stat('history','history','История',`${fmt(history)} ${runs}`)}
      <div class="taste-feedback"><div class="taste-ring" aria-hidden="true" style="background:${ring}">${icon('heart',22)}</div>
        <div class="taste-votes">${legend}</div></div>
    </section>`;
  }

  function artistChart(p) {
    const unit = p.source==='plays' ? 'Прослушиваний' : 'Треков';
    const rows = p.artists.map(({name,value}, i) => {
      const initials = name.split(/\s+/).slice(0,2).map(s => Array.from(s)[0]).join('').toUpperCase();
      const label = esc(`${name} · ${unit}: ${fmt(value)}. Подобрать по исполнителю`);
      return `<button class="taste-artist" data-taste-artist="${esc(name)}" aria-label="${label}" title="${label}">
        <span class="artist-avatar tile-${i}" aria-hidden="true">${esc(initials)}</span>
        <span class="taste-name"><strong>${esc(name)}</strong><span class="taste-bar"><i style="width:${ratio(value,p.artists[0].value)}%"></i></span></span>
        <b>${fmt(value)}</b>${icon('right',16)}</button>`;
    }).join('');
    return `<section class="taste-panel">
      ${heading('Исполнители',p.artistCount)}${coverage(p.withArtists,p.total)}
      ${rows ? `<div class="taste-list">${rows}</div><p>Нажми на имя, чтобы найти похожую музыку.</p>` :
        `<div class="taste-missing">В этих треках не указаны исполнители.${action('artists','Выбрать вручную','link')}</div>`}
    </section>`;
  }

  function genreChart(p) {
    const liked = p.source==='likes', label = liked ? 'тегов' : 'жанров';
    const basis = p.source==='plays' ? 'прослушиваний треков' : 'треков';
    const rows = p.genres.map(({name,value}) => {
      const share = ratio(value,p.genreWeight);
      return `<div class="taste-genre" title="${esc(name)} · ${fmt(value)} из ${fmt(p.genreWeight)} ${basis} с ${liked?'тегами':'жанрами'}">
        <strong>${esc(name)}</strong><b>${fmt(value)}</b><small>${share<1 ? '&lt;1' : Math.round(share)}%</small>
        <span class="taste-bar"><i style="width:${share}%"></i></span></div>`;
    }).join('');
    const missing = liked ? `У любимых треков пока нет тегов. Они появляются, когда в каталоге есть описание песни.` :
      `В этих треках нет жанров. Добавь плейлист в формате CSV со столбцом Genres.${action('exportHelp','Как получить CSV? '+icon('right',14),'link')}`;
    return `<section class="taste-panel">
      ${heading(liked?'Жанры и теги':'Жанры',p.genreCount)}${coverage(p.withGenres,p.total)}
      ${rows ? `<div class="taste-list">${rows}</div><p>У трека может быть несколько ${label}.</p>` :
        `<div class="taste-missing">${icon('disc',32)}${missing}</div>`}
    </section>`;
  }

  function soundChart(m, total) {
    const title = `<h3>${m.title}</h3>${total ? coverage(m.count,total) : ''}`;
    if (!m.weight) return `<section class="taste-panel">${title}<div class="taste-missing">Пока нет данных</div></section>`;
    const levels = m.labels.map((label,i) => `<div class="taste-level">
      <span>${label}</span><b>${fmt(m.bins[i])}</b></div>`).join('');
    return `<section class="taste-panel taste-${m.key}">${title}
      <div class="taste-mean"><strong>${fmt(Math.round(m.sum/m.weight))}</strong>${m.key==='tempo'?'BPM':'из 100'} · в среднем</div>
      <div class="taste-stack" aria-hidden="true">${m.bins.map(n => `<i style="width:${ratio(n,m.weight)}%"></i>`).join('')}</div>
      <div>${levels}</div></section>`;
  }

  function soundCharts(p) {
    if (p.sound.some(m => m.count)) {
      const same = p.sound.every(m => m.count===p.sound[0].count);
      return `<div class="taste-sound-head"><h2>Звучание</h2>${same ? coverage(p.sound[0].count,p.total) : ''}
        ${action('soundOptions',icon('sliders',16)+'Фильтры звучания','link')}</div>
        <div class="taste-sound">${p.sound.map(m => soundChart(m,same ? 0 : p.total)).join('')}</div>`;
    }
    return `<section class="taste-panel taste-no-sound">
      <span class="empty-icon">${icon('waves',26)}</span><div><h2>Настроение, энергия и темп</h2>
      ${coverage(0,p.total)}
      ${p.source==='likes' ?
        '<p>Для этих песен каталог не передал характеристики звучания. Они могут появиться у новых треков в избранном.</p>' :
        `<p>Для этих графиков добавь CSV с характеристиками звучания. В ссылках Spotify их нет.</p>
         <details><summary>Какие столбцы нужны?</summary>Tempo, Energy, Danceability, Valence, Acousticness, Instrumentalness и Speechiness.</details>`}
      </div>${p.source==='likes' ? action('home','К подборкам','button secondary') : action('import',icon('upload',16)+'Импорт музыки','button secondary')}
    </section>`;
  }

  function charts(source) {
    const p = profile(source);
    if (!p.total) {
      if (source==='likes') return empty('В избранном пока пусто','Нажми на сердце рядом с песней в подборке. Здесь ты увидишь, что общего у любимых треков.',action('home','К подборкам','button primary'));
      if (source==='plays') return empty('Нет данных о прослушиваниях','Добавь историю Spotify или CSV со столбцом Play Count. Тогда на графиках будут учитываться повторы.',action('historyHelp','Как добавить историю?','button secondary'));
      return empty('Нужны треки для анализа','Импортируй плейлист с названиями треков и исполнителей.',action('import','Импорт музыки','button primary'));
    }
    const note = source==='plays' ? `Прослушиваний: ${fmt(p.weight)} · ${amount(p.total)}` :
      source==='library' && p.total<state.songs.length ? `Распознано: ${fmt(p.total)} из ${fmt(state.songs.length)}` :
      `${amount(p.total)} · без повторов`;
    return `<div class="taste-note" role="status">${note}</div>
      <div class="taste-pair">${artistChart(p)}${genreChart(p)}</div>${soundCharts(p)}`;
  }

  window.insightsPage = function insightsPage() {
    if (!state.songs.length && !state.votes.length && !state.history.length) {
      return `<div class="tm-insights">${header('Мой вкус')}
        <section class="hero"><div class="art" aria-hidden="true"><div class="record"></div></div>
          <div class="hero-content"><div class="eyebrow">${icon('waves',18)} Исполнители, жанры и звучание</div>
            <h2>Какая музыка тебе ближе?</h2>
            <p>Для первых графиков импортируй плейлист или поставь лайки трекам из подборки.</p>
            <div class="actions">${action('artists',icon('artists',18)+'Выбрать исполнителя','button primary')}</div>
          </div></section></div>`;
    }
    // A rating can refresh this page while the user is comparing sources.
    const active = $('.tm-insights [data-taste-source][aria-pressed=true]');
    const source = active?.dataset.tasteSource || (!state.songs.some(t => !t.unidentified) && likes().length ? 'likes' :
      state.songs.length && state.songs.every(t => t.plays>0) ? 'plays' : 'library');
    const buttons = Object.entries(sources).map(([id,title]) =>
      `<button data-taste-source="${id}" aria-pressed="${source===id}">${title}</button>`).join('');
    return `<div class="tm-insights">
      ${header('Мой вкус',action('options',icon('sliders',17)+'Настроить подбор','button artist-shortcut'))}
      ${overview()}
      <div class="taste-sources" role="group" aria-label="Источник данных для графиков">${buttons}</div>
      <div class="taste-charts">${charts(source)}</div>
    </div>`;
  };

  // Keep the selector (and keyboard focus) intact when the chart data changes.
  document.addEventListener('click', e => {
    const button = e.target.closest('.tm-insights button');
    if (!button || busy) return;
    const {tasteArtist, tasteSource} = button.dataset;
    if (tasteArtist) openOptions('artists',tasteArtist);
    if (tasteSource && button.getAttribute('aria-pressed')!=='true') {
      const root = button.closest('.tm-insights');
      for (const b of $$('[data-taste-source]',root)) b.setAttribute('aria-pressed',String(b===button));
      $('.taste-charts',root).innerHTML = charts(tasteSource);
    }
  });
  // Space activates the focused control even when the preview player is open.
  document.addEventListener('keydown', e => {
    if (e.code==='Space' && e.target.closest?.('.tm-insights :is(button,summary)')) e.stopPropagation();
  },true);

  window.miniGuide = function miniGuide() {
    dialog('Мини-гайд',`<ol class="steps taste-steps">
      <li><h3>Выбери любимого исполнителя</h3>
        <p>Введи имя, нажми «Найти в каталоге» и выбери исполнителя из списка. Или скопируй треки в Spotify и вставь сюда: <kbd>Ctrl+V</kbd>.</p>
        <div class="actions">${action('artists',icon('artists',18)+'По исполнителям','button primary','autofocus')}
          ${action('import',icon('upload',17)+'Импорт музыки','button secondary')}</div></li>
      <li><h3>Нажми «Подобрать треки»</h3>
        <p>Одного исполнителя достаточно в любом режиме. Хочешь услышать новых исполнителей? Попробуй «Открытия».</p></li>
      <li><h3>Послушай и сохрани</h3>
        <p>Нажми на обложку, чтобы послушать фрагмент. Сердечко ${icon('heart',15)} добавит песню в «Избранное», а Spotify ${icon('spotify',15)} поставит фрагмент на паузу и откроет трек или поиск.</p>
        <p>Нажми на название, чтобы найти похожие песни. Или открой «Избранное» → «Подобрать по избранному», чтобы искать по всем трекам с сердцем.</p>
        <p>Стрелки ${icon('swap',15)} заменят одну песню. Её можно дослушать и вернуть через «Замены» над списком.</p></li>
    </ol>`,action('options',icon('sliders',16)+'Параметры подбора','link')+
      `<button data-page="insights" class="button secondary">${icon('waves',17)}Мой вкус</button>`,'wide tm-guide');
  };
})();
