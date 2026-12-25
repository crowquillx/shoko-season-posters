(() => {
  'use strict';

  const api = '/api/plugin/season-posters';
  const reasons = {
    SeasonMatch: 'Matched a TMDB season',
    MovieMatch: 'Matched a TMDB movie',
    ShowPosterOnMainSeason: 'Uses the TMDB show poster',
    SharedWithEarlierPart: 'Shares a TMDB season or movie with an earlier part',
    MixedSeasons: 'Episodes span several TMDB seasons',
    MultipleMovies: 'Links to several TMDB movies',
    MovieLinkedToSeason: 'Movie linked to a TMDB season, not a TMDB movie',
    SpecialsOnly: 'Only linked to TMDB specials',
    NoTmdbLink: 'No TMDB link',
    NoTmdbPosters: 'No TMDB posters available yet',
    LooksLikeAnotherPoster: 'Every TMDB poster looks the same as one used elsewhere in the show',
    Pinned: 'Locked: your choice',
    SetOutsidePlugin: 'Set outside this plugin',
  };
  // Filters that are not decision reasons, listed after them in the reason menu.
  const extraFilters = {
    'lookalike': 'Looks like another poster in its show',
    'show-review': 'Show poster needs review',
    'changed': 'Changed by the lookalike check',
  };
  const kinds = { TmdbSeason: 'TMDB season', TmdbMovie: 'TMDB movie', TmdbShow: 'TMDB show', TmdbSpecials: 'TMDB specials', AniDb: 'AniDB', Other: 'Other' };
  const splitPolicies = { '': 'Default', AniDbPoster: 'AniDB poster', NextTmdbPoster: 'Next TMDB poster', LeaveForManualChoice: 'Leave for me' };
  const showModes = { '': 'Default', JellyfinUpload: 'Own show poster', TmdbShowPosterOnMainSeason: 'TMDB show poster on main season', SameAsMainSeason: 'Same as main season' };
  const showTexts = { '': 'Default', FollowLanguages: 'Follow languages', TextlessFirst: 'Textless first' };
  const specialsModes = { '': 'Default', OwnPoster: 'Own poster', LeaveAlone: 'Main season\'s poster' };

  const el = {
    summary: document.getElementById('summary'),
    retry: document.getElementById('retry'),
    check: document.getElementById('check'),
    shows: document.getElementById('shows'),
    flagged: document.getElementById('flagged-only'),
    search: document.getElementById('search'),
    reason: document.getElementById('reason'),
    scan: document.getElementById('scan'),
    apply: document.getElementById('apply'),
    logos: document.getElementById('logos'),
    settingsToggle: document.getElementById('settings-toggle'),
    settings: document.getElementById('settings'),
  };
  const pageSize = 25;
  let plan = null;
  let visibleCount = pageSize;
  // Whether the plan shown is unfinished: 'running' while the server checks it for lookalikes, 'stopped' when that
  // failed or cannot be followed, and null once it is final. Nothing can be changed until then.
  let check = null;
  let following = 0;
  // Each listed show's plan and its section, by key, and each poster chooser by its panel.
  const listed = new Map();
  const chooserOf = new WeakMap();
  let keptChoosers = new Map();

  function apiKey() {
    try {
      return JSON.parse(localStorage.getItem('apiSession') ?? '{}').apikey ?? '';
    } catch {
      return '';
    }
  }

  async function call(path, options = {}) {
    const headers = { apikey: apiKey(), ...(options.headers ?? {}) };
    if (options.json !== undefined) headers['Content-Type'] = 'application/json';
    const response = await fetch(api + path, {
      method: options.method ?? 'GET',
      headers,
      body: options.json !== undefined ? JSON.stringify(options.json) : options.body,
      signal: options.signal,
    });
    if (response.status === 401 || response.status === 403) {
      throw Object.assign(new Error('Open this page from Shoko while signed in as an administrator.'), { denied: true });
    }
    if (!response.ok) throw Object.assign(new Error((await response.text()) || `Request failed (${response.status}).`), { status: response.status });
    return response.status === 204 ? null : response.json();
  }

  function make(tag, props = {}, ...children) {
    const node = Object.assign(document.createElement(tag), props);
    node.append(...children.filter((child) => child !== null && child !== undefined && child !== false));
    return node;
  }

  function imageUrl(imageId, remoteUrl, large) {
    if (!remoteUrl) return `/api/v3/Image/${imageId}`;
    return large ? remoteUrl.replace('/w342/', '/w780/') : remoteUrl;
  }

  /**
   * Small versions of posters on disk, from their source, since Shoko only serves the original. Shoko's copy replaces
   * one that fails to load, and all of them while the source does not answer. The browser says nothing about a source
   * that hangs, so when thumbnails in view stay empty, one small request finds out whether it still answers.
   */
  const thumbnails = (() => {
    // Longer on a slow connection, going by how long this page took to answer, since everything arrives late there.
    const page = performance.getEntriesByType('navigation')[0];
    const patience = Math.min(Math.max(4000, 10 * (page ? page.responseStart - page.requestStart : 0)), 15000);
    const retryAfter = 60000;
    const maxFailures = 5;
    const failed = new Set();
    let failures = 0;
    let down = false;
    let heardAt = -Infinity;
    let askedAt = -Infinity;
    let asking = false;
    let timer = null;

    const inView = new IntersectionObserver((entries) => {
      if (entries.some((entry) => entry.isIntersecting)) check();
    });

    function useShoko(node) {
      inView.unobserve(node);
      node.src = imageUrl(node.dataset.waitingFor);
      delete node.dataset.waitingFor;
    }

    function giveUp() {
      down = true;
      document.querySelectorAll('img[data-waiting-for]').forEach(useShoko);
    }

    // A source that answers but keeps failing, such as with 404, stays given up on.
    function heard() {
      down = failures >= maxFailures;
      heardAt = performance.now();
    }

    /**
     * Asks the source for the headers of a thumbnail. Any answer will do, and a late one still counts. Without
     * credentials the request gets a connection of its own, so it does not wait behind the thumbnails.
     */
    async function ask(url) {
      if (asking) return;
      asking = true;
      askedAt = performance.now();
      const tooLong = setTimeout(giveUp, patience);
      try {
        await fetch(url, { method: 'HEAD', mode: 'no-cors', credentials: 'omit', cache: 'no-store', signal: AbortSignal.timeout(retryAfter) });
        heard();
      } catch {
        giveUp();
      } finally {
        clearTimeout(tooLong);
        asking = false;
      }
      check();
    }

    function check() {
      if (timer !== null || asking || down) return;
      const node = [...document.querySelectorAll('img[data-waiting-for]')].find((candidate) => {
        const box = candidate.getBoundingClientRect();
        return box.width > 0 && box.bottom > 0 && box.top < innerHeight;
      });
      if (!node) return;
      const wait = heardAt + patience - performance.now();
      if (wait <= 0) {
        ask(node.src);
        return;
      }
      timer = setTimeout(() => {
        timer = null;
        check();
      }, wait);
    }

    return {
      /** Points an image at the small version, or at Shoko's copy when the small one is not to be had. */
      show(node, imageId, url) {
        if (down && performance.now() - askedAt > retryAfter) {
          failures = Math.min(failures, maxFailures - 1);
          ask(url);
        }
        if (down || failed.has(url)) {
          node.src = imageUrl(imageId);
          return;
        }
        node.dataset.waitingFor = imageId;
        node.addEventListener('load', () => {
          if (!node.dataset.waitingFor) return;
          delete node.dataset.waitingFor;
          inView.unobserve(node);
          failures = 0;
          heard();
        });
        node.addEventListener('error', () => {
          if (!node.dataset.waitingFor) return;
          failed.add(url);
          useShoko(node);
          failures += 1;
          if (failures >= maxFailures) giveUp();
          else ask(url);
        });
        node.src = url;
        inView.observe(node);
      },
    };
  })();

  function image(imageId, className, poster) {
    const node = make('img', { alt: '', loading: 'lazy', className: className ?? '' });
    if (poster?.thumbnailUrl) thumbnails.show(node, imageId, poster.thumbnailUrl);
    else node.src = imageUrl(imageId, poster?.remotePreviewUrl);
    return node;
  }

  function isTextless(poster) {
    return !poster.language || ['none', 'xx', 'zxx'].includes(poster.language.toLowerCase());
  }

  function languageLabel(poster) {
    return isTextless(poster) ? 'textless' : poster.language;
  }

  function describe(poster) {
    const size = poster.width && poster.height ? `${poster.width}×${poster.height}` : 'size unknown';
    const parts = [kinds[poster.kind] ?? poster.kind, size, languageLabel(poster)];
    if (!poster.isAvailable) parts.push('downloads when chosen');
    return parts.join(' · ');
  }

  function lookalikeText(item) {
    return item.likeness === 'SameImage' ? `Looks the same as ${item.usedBy}` : `Same artwork as ${item.usedBy}`;
  }

  /** Marks a control that changes something, which stays off until the plan is final. */
  function changes(node) {
    node.dataset.changes = '';
    node.disabled = check !== null;
    return node;
  }

  function changedBadge(changed) {
    return changed ? [make('span', { className: 'badge similar', textContent: extraFilters.changed })] : [];
  }

  function lookalikeBadges(items) {
    return (items ?? []).map((item) => make('span', {
      className: `badge ${item.likeness === 'SameImage' ? 'review' : 'similar'}`,
      textContent: lookalikeText(item),
    }));
  }

  async function run(work, message) {
    const buttons = document.querySelectorAll('button, select');
    buttons.forEach((node) => { node.disabled = true; });
    const release = () => buttons.forEach((node) => { node.disabled = check !== null && 'changes' in node.dataset; });
    el.summary.textContent = message;
    el.summary.classList.remove('error');
    try {
      await work();
    } catch (error) {
      el.summary.textContent = error.message;
      el.summary.classList.add('error');
      release();
      return false;
    }
    release();
    return true;
  }

  /**
   * Shows the latest plan, or the one a new scan makes. After a failure, Retry loads the plan without a new scan. The
   * first plan after a server start may come unfinished, and is then replaced once the server is done with it.
   */
  async function reload(scan = false) {
    following += 1;
    let next;
    try {
      next = await (scan ? call('/scan', { method: 'POST' }) : call('/plan?early=true'));
    } catch (error) {
      if (check) stopCheck(error.message);
      else el.retry.hidden = false;
      throw error;
    }
    el.retry.hidden = true;
    showPlan(next);
    if (check) follow();
  }

  /** Sets what the bar above the list says, and turns the controls that change something on or off with it. */
  function setCheck(state, text, buttonText, onClick) {
    if (state !== check) {
      check = state;
      document.querySelectorAll('[data-changes]').forEach((node) => { node.disabled = check !== null; });
    }
    el.check.hidden = !text;
    // Set only when it differs, so a screen reader does not read it out again.
    const label = el.check.querySelector('span');
    if (label.textContent !== (text ?? '')) label.textContent = text ?? '';
    const button = el.check.querySelector('button');
    button.hidden = !buttonText;
    button.disabled = false;
    button.textContent = buttonText ?? '';
    button.onclick = onClick ?? null;
  }

  const showChecking = (prefix = '') => setCheck('running', `${prefix}Still checking these posters for lookalikes, which can take a few minutes. Some may change. You can look around now. Choosing, applying and settings come back when the check is done.`);

  function stopCheck(reason) {
    setCheck('stopped', `The lookalike check is not finished: ${reason.replace(/\.?$/, '.')} These posters may still change, so nothing can be chosen or applied yet.`, 'Retry', () => run(() => reload(), 'Loading…'));
  }

  /** Shows a plan. One that replaces an unfinished one keeps the reader's place, and marks what the check changed. */
  function showPlan(next) {
    const wasUnfinished = plan?.checking;
    const restorePlace = wasUnfinished ? keepPlace() : null;
    const changed = plan && !next.checking ? markChanged(plan, next) : 0;
    plan = next;
    if (next.checking) {
      showChecking();
    } else if (wasUnfinished) {
      const result = changed ? `${changed} ${changed === 1 ? 'poster' : 'posters'} changed. To see them all, untick "Needs review only" and pick "${extraFilters.changed}" in the reason menu.` : 'No posters changed.';
      setCheck(null, `Lookalike check done. ${result}`, 'Dismiss', () => setCheck(null));
    }
    render(wasUnfinished);
    restorePlace?.();
  }

  /**
   * Marks the posters that differ from the unfinished plan and returns how many do. Later plans keep the mark until
   * the poster is applied, chosen or changed again.
   */
  function markChanged(before, after) {
    const earlier = new Map(before.shows.map((show) => [show.key, show]));
    let count = 0;
    const mark = (was, is, idOf, pending) => {
      const changed = before.checking ? Boolean(was) && idOf(was) !== idOf(is) : Boolean(was?.changed) && pending && idOf(was) === idOf(is);
      count += changed ? 1 : 0;
      // Left out of a show that did not change, so it still equals the one it replaces.
      return changed || undefined;
    };
    for (const show of after.shows) {
      const was = earlier.get(show.key);
      if (!was) continue;
      show.showPosterChanged = mark({ ...was, changed: was.showPosterChanged }, show, (item) => item.jellyfinPosterImageId, show.showPosterPending);
      show.specialsPosterChanged = mark({ ...was, changed: was.specialsPosterChanged }, show, (item) => item.specialsPosterImageId, show.specialsPosterPending);
      // A show only Silo sees repeats the entries of other shows.
      if (show.isSiloOnly) continue;
      for (const series of show.series) {
        series.changed = mark(was.series.find((item) => item.seriesId === series.seriesId), series, (item) => item.imageId, series.action === 'SetPreferred');
      }
    }
    return count;
  }

  const isChanged = (show) => Boolean(show.showPosterChanged || show.specialsPosterChanged || show.series.some((series) => series.changed));

  /**
   * Waits for the server to finish the plan shown, then shows the finished one. A lost connection or a server restart
   * is waited out for a while; a new server takes the check up again when asked about it.
   */
  async function follow() {
    following += 1;
    const mine = following;
    const pause = (time) => new Promise((resolve) => { setTimeout(resolve, time); });
    let failingSince = null;
    while (mine === following) {
      try {
        const state = await call(failingSince === null ? '/plan/check' : '/plan/check?now=true', { signal: AbortSignal.timeout(45000) });
        if (mine !== following) return;
        if (state.failed) {
          stopCheck('it failed. Shoko\'s log says why.');
          return;
        }
        if (!state.checking) {
          const next = await call('/plan?early=true', { signal: AbortSignal.timeout(120000) });
          if (mine !== following) return;
          if (!next.checking) {
            showPlan(next);
            return;
          }
        }
        failingSince = null;
        showChecking();
        await pause(1000);
      } catch (error) {
        if (mine !== following) return;
        failingSince ??= performance.now();
        if (error.denied || performance.now() - failingSince > 120000) {
          stopCheck(error.denied ? error.message : 'Shoko does not answer.');
          return;
        }
        showChecking('Shoko does not answer, trying again. ');
        await pause(3000);
      }
    }
  }

  /**
   * Notes what is in view, and returns a function that puts it back there after the list has changed: an open chooser
   * if there is one, or else the first item that starts in view.
   */
  function keepPlace() {
    const top = (node) => node.getBoundingClientRect().top;
    const inView = [...el.shows.querySelectorAll('[data-place]')].filter((node) => {
      const box = node.getBoundingClientRect();
      return box.height > 0 && box.bottom > 0 && box.top < innerHeight;
    });
    const rank = (node) => (node.classList.contains('chooser') ? 0 : top(node) >= 0 ? 1 : 2);
    const places = inView.sort((a, b) => rank(a) - rank(b) || Math.abs(top(a)) - Math.abs(top(b))).map((node) => [node.dataset.place, top(node)]);
    // At the very top the reader has not started on the list, unless a chooser is open.
    const stay = scrollY === 0 && !el.shows.querySelector('.chooser:not([hidden])');
    const focused = document.activeElement;
    const focusedShow = focused?.closest('.show')?.dataset.place;
    return () => {
      if (focused?.isConnected) {
        if (document.activeElement !== focused) focused.focus({ preventScroll: true });
      } else if (focusedShow) {
        focusShow(listed.get(focusedShow)?.node);
      }
      if (stay) return;
      const now = new Map([...el.shows.querySelectorAll('[data-place]')].map((node) => [node.dataset.place, node]));
      const kept = places.find(([place]) => now.has(place));
      if (kept) scrollBy(0, top(now.get(kept[0])) - kept[1]);
    };
  }

  // Focuses the heading, not the first button, so a second Enter does nothing.
  function focusShow(node) {
    const heading = node?.querySelector('h2');
    if (!heading) return;
    heading.tabIndex = -1;
    heading.focus({ preventScroll: true });
  }

  /** Reloads after a change that is already kept, so a failure here must not read as if the change failed. */
  async function reloadAfter(done, scan = false) {
    try {
      await reload(scan);
    } catch (error) {
      throw new Error(`${done} The list below could not be refreshed and may be out of date: ${error.message}`);
    }
  }

  function act(work, message) {
    return run(async () => {
      await work();
      await reloadAfter('Saved.');
    }, message);
  }

  // The page runs in Shoko's sandboxed iframe, which blocks confirm() and alert(), so results are shown in the
  // summary line instead.
  function describeApply(result) {
    const parts = [`${result.changed} posters set`];
    if (result.failed) parts.push(`${result.failed} failed`);
    if (result.jellyfinUploaded || result.jellyfinFailed) {
      parts.push(`${result.jellyfinUploaded} show posters uploaded to Jellyfin${result.jellyfinFailed ? ` (${result.jellyfinFailed} failed)` : ''}`);
    }
    if (result.showPostersFailed) parts.push(`${result.showPostersFailed} show posters could not be downloaded`);
    return `Applied: ${parts.join(', ')}.`;
  }

  function apply(showKeys, message) {
    return run(async () => {
      const result = await call('/apply', { method: 'POST', json: showKeys ? { showKeys } : {} });
      await reloadAfter(describeApply(result));
      el.summary.textContent = `${describeApply(result)} ${el.summary.textContent}`;
      el.summary.classList.toggle('error', result.failed > 0 || result.jellyfinFailed > 0);
    }, message);
  }

  // A second click within a few seconds confirms, since the sandbox blocks confirm().
  function confirmClick(button, prompt, onConfirm) {
    const label = button.textContent;
    let timer = null;
    button.addEventListener('click', () => {
      if (timer === null) {
        button.textContent = prompt();
        button.classList.add('confirming');
        timer = setTimeout(() => {
          timer = null;
          button.textContent = label;
          button.classList.remove('confirming');
        }, 5000);
        return;
      }
      clearTimeout(timer);
      timer = null;
      button.textContent = label;
      button.classList.remove('confirming');
      onConfirm();
    });
  }

  function select(labelText, options, value, onChange) {
    const control = make('select', { value });
    for (const [optionValue, label] of Object.entries(options)) {
      control.append(make('option', { value: optionValue, textContent: label, selected: optionValue === value }));
    }
    control.addEventListener('change', () => onChange(control.value));
    changes(control);
    return make('label', {}, labelText, control);
  }

  function uploadButton(path) {
    const input = make('input', { type: 'file', accept: 'image/*', hidden: true });
    input.addEventListener('change', () => {
      const file = input.files?.[0];
      if (!file) return;
      const body = new FormData();
      body.append('file', file);
      act(() => call(path, { method: 'POST', body }), 'Uploading…');
    });
    const button = changes(make('button', { type: 'button', textContent: 'Upload your own' }));
    button.addEventListener('click', () => input.click());
    return [button, input];
  }

  // A full-size look at a poster before choosing it. A plain overlay rather than <dialog>, since Shoko's sandboxed
  // frame may block modal dialogs.
  const viewer = (() => {
    const picture = make('img', { alt: '' });
    const title = make('h3');
    const details = make('p');
    const notes = make('div', { className: 'badges' });
    const use = changes(make('button', { type: 'button', className: 'primary', textContent: 'Use this poster' }));
    const previous = make('button', { type: 'button', textContent: '‹ Previous', title: 'Left arrow' });
    const next = make('button', { type: 'button', textContent: 'Next ›', title: 'Right arrow' });
    const close = make('button', { type: 'button', textContent: 'Close', title: 'Escape' });
    const panel = make(
      'div',
      { className: 'viewer-panel', role: 'dialog', ariaModal: 'true', ariaLabel: 'Poster preview' },
      picture,
      make('div', { className: 'viewer-info' }, title, details, notes, make('div', { className: 'series-actions' }, use, previous, next, close)),
    );
    const overlay = make('div', { className: 'viewer', hidden: true }, panel);
    document.body.append(overlay);

    let list = [];
    let index = 0;
    let options = {};

    function show() {
      const poster = list[index];
      picture.src = imageUrl(poster.imageId, poster.remotePreviewUrl, true);
      title.textContent = options.title ?? 'Poster';
      details.textContent = [describe(poster), poster.rating ? `rated ${poster.rating.toFixed(1)}` : null].filter(Boolean).join(' · ');
      const inUse = poster.imageId === options.selectedId?.();
      notes.replaceChildren(
        ...(inUse ? [make('span', { className: 'badge', textContent: 'In use' })] : []),
        ...lookalikeBadges(options.lookalikes?.(poster.imageId)),
      );
      use.hidden = !options.choose || inUse;
      previous.hidden = next.hidden = list.length < 2;
    }

    function hide() {
      overlay.hidden = true;
      options.returnFocus?.focus();
    }

    function step(delta) {
      index = (index + delta + list.length) % list.length;
      show();
    }

    use.addEventListener('click', () => {
      const poster = list[index];
      const choose = options.choose;
      hide();
      act(() => choose(poster.imageId), 'Saving…');
    });
    previous.addEventListener('click', () => step(-1));
    next.addEventListener('click', () => step(1));
    close.addEventListener('click', hide);
    overlay.addEventListener('click', (event) => { if (event.target === overlay) hide(); });
    document.addEventListener('keydown', (event) => {
      if (overlay.hidden) return;
      if (event.key === 'Escape') hide();
      else if (event.key === 'ArrowLeft') step(-1);
      else if (event.key === 'ArrowRight') step(1);
    });

    return {
      open(posters, start, opts) {
        list = posters;
        index = Math.max(0, start);
        options = { ...opts, returnFocus: document.activeElement };
        overlay.hidden = false;
        show();
        (use.hidden || use.disabled ? close : use).focus();
      },
      /** Draws the notes again after the plan or the lookalikes changed. */
      refresh() {
        if (!overlay.hidden) show();
      },
    };
  })();

  /**
   * A poster chooser with filters and a preview. Fetches its posters only when opened, since a library has
   * thousands, and asks the server which posters in the show each one looks like.
   */
  function chooser({ label, count, plannedId, showKey, seriesId, specials = false, title, choose }) {
    const place = `${showKey}/${specials ? 'specials' : seriesId ?? 'show'}/chooser`;
    const kept = keptChoosers.get(place);
    if (kept) {
      kept.replan(plannedId);
      return kept;
    }
    let selectedId = plannedId;
    let drawAgain = null;
    let compare = null;
    const panel = make('div', { className: 'chooser', hidden: true });
    panel.dataset.place = place;
    const toggle = make('button', { type: 'button', textContent: `${label} (${count})`, ariaExpanded: 'false' });
    let built = false;
    let loading = null;
    toggle.addEventListener('click', () => {
      panel.hidden = !panel.hidden;
      toggle.ariaExpanded = String(!panel.hidden);
      // Closing gives up on a slow request, and opening again starts a new one.
      loading?.abort();
      if (!panel.hidden && !built) load();
    });

    function notice(text, buttonText, onClick) {
      const button = make('button', { type: 'button', textContent: buttonText });
      button.addEventListener('click', onClick);
      return make('div', { className: 'chooser-notice', role: 'status' }, make('p', { className: 'error', textContent: text }), button);
    }

    const refreshNotice = (text) => notice(text, 'Refresh the list', () => run(() => reload(), 'Loading…'));

    async function load() {
      const request = new AbortController();
      loading = request;
      panel.replaceChildren(make('p', { className: 'chooser-status', role: 'status', textContent: 'Loading posters…' }));
      const query = seriesId === null ? `specials=${specials}` : `seriesId=${seriesId}`;
      try {
        const found = await call(`/shows/${encodeURIComponent(showKey)}/alternatives?${query}`, { signal: request.signal });
        // The list may have been drawn again meanwhile, which replaces this chooser.
        if (request.signal.aborted || !panel.isConnected) return;
        built = true;
        toggle.textContent = `${label} (${found.posters.length})`;
        panel.replaceChildren();
        // An unfinished plan is about to be replaced anyway.
        if (found.imageId !== plannedId && !check) {
          panel.append(refreshNotice('The plan has changed since this list was loaded.'));
        }
        selectedId = found.imageId;
        build(found.posters);
      } catch (error) {
        if (request.signal.aborted) return;
        panel.replaceChildren(error.status === 404 ? refreshNotice(error.message) : notice(`Could not load the posters: ${error.message}`, 'Retry', load));
      }
    }

    function build(posters) {
      const filters = { language: '', kind: '' };
      let lookalikes = null;
      const status = make('p', { className: 'chooser-status' });
      const grid = make('div', { className: 'choices' });

      const languages = [...new Set(posters.map(languageLabel))].sort((a, b) => (a === 'textless' ? -1 : b === 'textless' ? 1 : a.localeCompare(b)));
      const sources = [...new Set(posters.map((poster) => poster.kind))];
      const chips = (name, values, labels) => {
        const row = make('div', { className: 'chips', role: 'group', ariaLabel: name });
        const buttons = [['', 'All'], ...values.map((value) => [value, labels?.[value] ?? value])].map(([value, text]) => {
          const count = value === '' ? posters.length : posters.filter((poster) => (name === 'Language' ? languageLabel(poster) : poster.kind) === value).length;
          const chip = make('button', { type: 'button', className: 'chip', textContent: `${text} ${count}`, ariaPressed: String(value === '') });
          chip.addEventListener('click', () => {
            filters[name === 'Language' ? 'language' : 'kind'] = value;
            buttons.forEach((other) => { other.ariaPressed = String(other === chip); });
            draw();
          });
          return chip;
        });
        row.append(...buttons);
        return row;
      };

      const visible = () => posters.filter((poster) => (!filters.language || languageLabel(poster) === filters.language)
        && (!filters.kind || poster.kind === filters.kind));
      const lookalikesOf = (imageId) => lookalikes?.[imageId] ?? [];

      function draw() {
        const shown = visible();
        grid.replaceChildren(...shown.map((poster, position) => {
          const similar = lookalikesOf(poster.imageId);
          const tile = make(
            'button',
            {
              type: 'button',
              className: `choice${poster.imageId === selectedId ? ' selected' : ''}${similar.some((item) => item.likeness === 'SameImage') ? ' same' : similar.length ? ' similar' : ''}`,
              title: [describe(poster), ...similar.map(lookalikeText)].join('\n'),
            },
            image(poster.imageId, '', poster),
            make('span', { textContent: describe(poster) }),
            poster.imageId === selectedId ? make('span', { className: 'tag', textContent: 'In use' }) : null,
            similar.length ? make('span', { className: 'tag warn', textContent: similar.map(lookalikeText).join('; ') }) : null,
          );
          tile.addEventListener('click', () => viewer.open(shown, position, { title, selectedId: () => selectedId, choose, lookalikes: lookalikesOf }));
          return tile;
        }));
        if (shown.length === 0) grid.append(make('p', { textContent: 'No posters match these filters.' }));
      }

      panel.append(...[
        languages.length > 1 ? chips('Language', languages) : null,
        sources.length > 1 ? chips('Source', sources, kinds) : null,
        status,
        grid,
      ].filter(Boolean));
      draw();
      drawAgain = draw;

      compare = () => {
        // The server compares with the finished plan, so it would only answer then.
        if (check) {
          status.textContent = 'Which of these look like a poster already in this show is not known until the lookalike check is done.';
          return;
        }
        status.textContent = 'Checking which posters look like ones already in this show…';
        call('/lookalikes', { method: 'POST', json: { showKey, seriesId, specials, imageIds: posters.map((poster) => poster.imageId) } })
          .then((result) => {
            lookalikes = result.images;
            const count = Object.values(lookalikes).filter((items) => items.length > 0).length;
            status.textContent = count ? `${count} of these look like a poster already in this show.` : 'None of these look like a poster already in this show.';
            draw();
            viewer.refresh();
          })
          .catch((error) => {
            status.textContent = `Could not check for lookalikes: ${error.message}`;
          });
      };
      compare();
    }

    const self = {
      toggle,
      panel,
      place,
      /** Moves on to a newer plan's poster, keeping the list and its filters. */
      replan(newId) {
        plannedId = newId;
        if (!built) {
          loading?.abort();
          load();
          return;
        }
        selectedId = newId;
        drawAgain();
      },
      /** Finds the lookalikes that could not be found before the plan was final. */
      compare: () => compare?.(),
    };
    chooserOf.set(panel, self);
    return self;
  }

  function previewCard(imageId, poster, label, note, { big = false, lookalike = false } = {}) {
    const picture = imageId
      ? image(imageId, 'preview-image', poster)
      : make('div', { className: 'preview-image empty', textContent: 'No poster' });
    const card = make(
      imageId ? 'button' : 'div',
      { className: `preview-card${big ? ' big' : ''}${lookalike ? ' lookalike' : ''}`, title: note ? `${label}\n${note}` : label },
      picture,
      make('span', { className: 'preview-label', textContent: label }),
    );
    if (imageId) {
      card.type = 'button';
      card.addEventListener('click', () => {
        viewer.open([poster ?? { imageId, kind: 'Other', isAvailable: true }], 0, { title: label });
      });
    }
    return card;
  }

  /** What a client will show: the show poster beside each season's. */
  function renderPreview(show) {
    const main = show.series.find((series) => series.seriesId === show.mainSeriesId) ?? show.series[0];
    const specialsId = show.specialsPosterImageId ?? main?.imageId;
    const specialsCard = show.hasSpecials
      ? previewCard(
        specialsId,
        show.specialsPoster,
        'Specials',
        show.specialsPosterImageId ? show.specialsPosterSource : 'Shows the main season\'s poster',
        { lookalike: show.specialsPosterLooksLike.length > 0 || !show.specialsPosterImageId },
      )
      : null;
    return make(
      'div',
      { className: 'preview' },
      previewCard(show.showPosterImageId, show.showPoster, 'Show', show.showPosterSource, {
        big: true,
        lookalike: show.showPosterLooksLike.length > 0,
      }),
      specialsCard,
      make('div', { className: 'preview-seasons' }, ...show.series.map((series) => previewCard(
        series.imageId,
        series.poster,
        series.title,
        series.match,
        { lookalike: series.looksLike.length > 0 },
      ))),
    );
  }

  function renderShowPoster(show) {
    if (show.showMode !== 'JellyfinUpload' && !show.showPosterPinned) {
      return make('p', { className: 'show-poster-note', textContent: `${show.showPosterSource ?? 'The main season\'s poster'} is the show poster. Choose "Own show poster" to give the show a poster of its own.` });
    }

    const badges = make('div', { className: 'badges' });
    if (show.showPosterNeedsReview) badges.append(make('span', { className: 'badge review', textContent: 'Needs review' }));
    if (show.showPosterPinned) badges.append(make('span', { className: 'badge locked', textContent: 'Locked', title: 'Your choice. It stays whatever the settings say until you unlock it.' }));
    if (show.showPosterPending) badges.append(make('span', { className: 'badge', textContent: 'Change pending' }));
    badges.append(...lookalikeBadges(show.showPosterLooksLike), ...changedBadge(show.showPosterChanged));

    const actions = make('div', { className: 'series-actions' });
    const picker = show.showPosterAlternativeCount > 0
      ? chooser({
        label: 'Choose the show poster',
        count: show.showPosterAlternativeCount,
        plannedId: show.showPosterImageId,
        showKey: show.key,
        seriesId: null,
        title: `Show poster for ${show.title}`,
        choose: (imageId) => call(`/shows/${encodeURIComponent(show.key)}/poster`, { method: 'PUT', json: { imageId } }),
      })
      : null;
    if (picker) actions.append(picker.toggle);
    actions.append(...uploadButton(`/shows/${encodeURIComponent(show.key)}/poster/upload`));
    if (show.showPosterPinned) {
      const auto = changes(make('button', { type: 'button', textContent: 'Unlock', title: 'Return to automatic: the plugin chooses again' }));
      auto.addEventListener('click', () => act(() => call(`/shows/${encodeURIComponent(show.key)}/poster`, { method: 'DELETE' }), 'Saving…'));
      actions.append(auto);
    }

    return make(
      'div',
      { className: 'show-poster' },
      make('h3', { textContent: 'Show poster' }),
      make('p', { textContent: show.showPosterImageId ? `${show.showPosterSource}. Applied with the show.` : 'No poster of its own yet. Choose or upload one.' }),
      badges,
      actions,
      picker?.panel,
    );
  }

  function renderSpecialsPoster(show) {
    if (!show.hasSpecials) return null;
    if (show.specialsMode !== 'OwnPoster' && !show.specialsPosterPinned) {
      return make('p', { className: 'show-poster-note', textContent: 'The specials season shows the main season\'s poster. Choose "Own poster" under Specials poster to give it one.' });
    }

    const badges = make('div', { className: 'badges' });
    if (show.specialsPosterPinned) badges.append(make('span', { className: 'badge locked', textContent: 'Locked', title: 'Your choice. It stays whatever the settings say until you unlock it.' }));
    if (show.specialsPosterPending) badges.append(make('span', { className: 'badge', textContent: 'Change pending' }));
    badges.append(...lookalikeBadges(show.specialsPosterLooksLike), ...changedBadge(show.specialsPosterChanged));

    const path = `/shows/${encodeURIComponent(show.key)}/specials-poster`;
    const actions = make('div', { className: 'series-actions' });
    const picker = show.specialsPosterAlternativeCount > 0
      ? chooser({
        label: 'Choose the specials poster',
        count: show.specialsPosterAlternativeCount,
        plannedId: show.specialsPosterImageId,
        showKey: show.key,
        seriesId: null,
        specials: true,
        title: `Specials poster for ${show.title}`,
        choose: (imageId) => call(path, { method: 'PUT', json: { imageId } }),
      })
      : null;
    if (picker) actions.append(picker.toggle);
    actions.append(...uploadButton(`${path}/upload`));
    if (show.specialsPosterPinned) {
      const auto = changes(make('button', { type: 'button', textContent: 'Unlock', title: 'Return to automatic: the plugin chooses again' }));
      auto.addEventListener('click', () => act(() => call(path, { method: 'DELETE' }), 'Saving…'));
      actions.append(auto);
    }

    return make(
      'div',
      { className: 'show-poster' },
      make('h3', { textContent: 'Specials poster' }),
      make('p', {
        textContent: show.specialsPosterImageId
          ? `${show.specialsPosterSource}. Applied with the show.`
          : 'Nothing unlike the other posters was found, so specials keep the main season\'s poster. Choose or upload one.',
      }),
      badges,
      actions,
      picker?.panel,
    );
  }

  function renderSeries(show, series) {
    const poster = series.imageId
      ? image(series.imageId, 'current', series.poster)
      : make('div', { className: 'current empty', textContent: 'No poster' });

    const badges = make('div', { className: 'badges' });
    if (series.needsReview) badges.append(make('span', { className: 'badge review', textContent: 'Needs review' }));
    if (series.reason === 'Pinned') badges.append(make('span', { className: 'badge locked', textContent: 'Locked', title: 'Your choice. It stays whatever the settings say until you unlock it.' }));
    if (series.isMovieType) badges.append(make('span', { className: 'badge', textContent: 'Movie' }));
    if (series.kind) badges.append(make('span', { className: 'badge', textContent: kinds[series.kind] ?? series.kind }));
    if (series.action === 'SetPreferred') badges.append(make('span', { className: 'badge', textContent: 'Change pending' }));
    badges.append(...lookalikeBadges(series.looksLike), ...changedBadge(series.changed));

    const actions = make('div', { className: 'series-actions' });
    const picker = chooser({
      label: 'Choose another poster',
      count: series.alternativeCount,
      plannedId: series.imageId,
      showKey: show.key,
      seriesId: series.seriesId,
      title: series.title,
      choose: (imageId) => call(`/series/${series.seriesId}/pin`, { method: 'PUT', json: { imageId } }),
    });
    actions.append(picker.toggle);
    if (series.needsReview && series.imageId) {
      const keep = changes(make('button', { type: 'button', textContent: 'Keep this poster' }));
      keep.addEventListener('click', () => act(
        () => call(`/series/${series.seriesId}/pin`, { method: 'PUT', json: { imageId: series.imageId } }),
        'Saving…',
      ));
      actions.append(keep);
    }
    if (series.reason === 'Pinned' || series.reason === 'SetOutsidePlugin') {
      const auto = changes(make('button', series.reason === 'Pinned'
        ? { type: 'button', textContent: 'Unlock', title: 'Return to automatic: the plugin chooses again' }
        : { type: 'button', textContent: 'Let the plugin choose', title: 'Hand this poster, set outside the plugin, over to automatic' }));
      auto.addEventListener('click', () => act(() => call(`/series/${series.seriesId}/pin`, { method: 'DELETE' }), 'Saving…'));
      actions.append(auto);
    }
    actions.append(...uploadButton(`/series/${series.seriesId}/upload`));

    const reasonText = series.reason === 'NoTmdbPosters' || series.reason === 'LooksLikeAnotherPoster'
      ? `${series.match}. ${reasons[series.reason]}.`
      : `${series.match}.`;
    const entry = make(
      'article',
      { className: 'series' },
      poster,
      make('div', {}, make('h3', { textContent: series.title }), make('p', { textContent: reasonText }), badges, actions, picker.panel),
    );
    entry.dataset.place = `${show.key}/${series.seriesId}`;
    return entry;
  }

  function saveShow(show, changes) {
    return call(`/shows/${encodeURIComponent(show.key)}`, { method: 'PUT', json: changes });
  }

  function renderShow(show) {
    const options = make(
      'div',
      { className: 'show-options' },
      show.isSiloOnly
        ? null
        : select('Split seasons', splitPolicies, show.splitPolicy, (value) => act(() => saveShow(show, { splitPolicy: value }), 'Saving…')),
      select('Show poster', showModes, show.showMode, (value) => act(() => saveShow(show, { showMode: value }), 'Saving…')),
      show.showMode === 'JellyfinUpload'
        ? select('Show poster text', showTexts, show.showText, (value) => act(() => saveShow(show, { showText: value }), 'Saving…'))
        : null,
      show.hasSpecials
        ? select('Specials poster', specialsModes, show.specialsMode, (value) => act(() => saveShow(show, { specialsMode: value }), 'Saving…'))
        : null,
    );
    const applyButton = changes(make('button', { type: 'button', textContent: 'Apply this show' }));
    applyButton.addEventListener('click', () => apply([show.key], 'Applying…'));

    const section = make(
      'section',
      { className: 'show' },
      make(
        'div',
        { className: 'show-head' },
        make('h2', {}, show.title, show.isSiloOnly ? make('span', { className: 'badge', textContent: 'Silo only' }) : null),
        applyButton,
      ),
      show.isSiloOnly
        ? make('p', { className: 'show-poster-note', textContent: 'This group has sub-groups. Jellyfin shows each of its own series as a show of its own, but Silo shows them together as this show. Their season posters are set in their own shows, so only the show and specials posters are chosen here.' })
        : null,
      options,
      renderPreview(show),
      renderShowPoster(show),
      renderSpecialsPoster(show),
      ...(show.isSiloOnly ? [] : show.series.map((series) => renderSeries(show, series))),
    );
    section.dataset.place = show.key;
    listed.set(show.key, { show, node: section });
    return section;
  }

  function updateReasonFilter(allSeries) {
    const counts = new Map();
    for (const series of allSeries) counts.set(series.reason, (counts.get(series.reason) ?? 0) + 1);
    const lookalikeShows = plan.shows.filter(hasLookalike).length;
    const showReviews = plan.shows.filter((show) => show.showPosterNeedsReview).length;
    const changedShows = plan.shows.filter(isChanged).length;
    const selected = el.reason.value;
    // A reason that is filtered on stays in the menu when a newer plan has none of it.
    if (selected && !(selected in extraFilters) && !counts.has(selected)) counts.set(selected, 0);
    el.reason.replaceChildren(
      make('option', { value: '', textContent: 'Any reason' }),
      ...[...counts].sort((a, b) => b[1] - a[1]).map(([reason, count]) => make('option', {
        value: reason,
        textContent: `${reasons[reason] ?? reason} (${count})`,
        selected: reason === selected,
      })),
      lookalikeShows || selected === 'lookalike' ? make('option', { value: 'lookalike', textContent: `${extraFilters.lookalike} (${lookalikeShows} shows)`, selected: selected === 'lookalike' }) : null,
      showReviews || selected === 'show-review' ? make('option', { value: 'show-review', textContent: `${extraFilters['show-review']} (${showReviews})`, selected: selected === 'show-review' }) : null,
      changedShows || selected === 'changed' ? make('option', { value: 'changed', textContent: `${extraFilters.changed} (${changedShows} shows)`, selected: selected === 'changed' }) : null,
    );
  }

  function hasLookalike(show) {
    return show.showPosterLooksLike.length > 0
      || show.specialsPosterLooksLike.length > 0
      || show.series.some((series) => series.looksLike.length > 0);
  }

  /**
   * Lists the shows that match the filters. To replace an unfinished plan, `keep` leaves the sections of
   * shows that did not change, keeps open choosers open, and lists every show that was listed and still matches.
   */
  function render(keep = false) {
    const query = el.search.value.trim().toLowerCase();
    const flaggedOnly = el.flagged.checked;
    const reason = el.reason.value;
    const matches = (show) => !query
      || show.title.toLowerCase().includes(query)
      || show.series.some((series) => series.title.toLowerCase().includes(query));
    const hasReason = (show) => {
      if (!reason) return true;
      if (reason === 'lookalike') return hasLookalike(show);
      if (reason === 'show-review') return show.showPosterNeedsReview;
      if (reason === 'changed') return isChanged(show);
      return show.series.some((series) => series.reason === reason);
    };
    const before = new Map(keep ? listed : []);
    const open = keep ? [...el.shows.querySelectorAll('.chooser:not([hidden])')].map((panel) => chooserOf.get(panel)) : [];
    const inUse = new Set(open.map((item) => item.panel.closest('.show').dataset.place));
    const shows = plan.shows.filter((show) => inUse.has(show.key) || ((!flaggedOnly || show.needsReview) && hasReason(show) && matches(show)));
    if (keep) visibleCount = Math.max(visibleCount, shows.findLastIndex((show) => before.has(show.key)) + 1);
    const allSeries = plan.shows.flatMap((show) => show.series);
    const flagged = plan.shows.filter((show) => show.showPosterNeedsReview).length + allSeries.filter((series) => series.needsReview).length;
    const pending = allSeries.filter((series) => series.action === 'SetPreferred').length + plan.shows.filter((show) => show.showPosterPending).length + plan.shows.filter((show) => show.specialsPosterPending).length;
    updateReasonFilter(allSeries);
    const showCount = () => {
      el.summary.textContent = `${plan.shows.length} shows, ${flagged} need review, ${pending} changes pending. Showing ${Math.min(shows.length, visibleCount)} of ${shows.length}.`;
      el.summary.classList.remove('error');
    };
    showCount();
    listed.clear();
    keptChoosers = new Map(open.map((item) => [item.place, item]));
    place(shows.slice(0, visibleCount).map((show) => {
      const old = before.get(show.key);
      if (!old || JSON.stringify(old.show) !== JSON.stringify(show)) return renderShow(show);
      listed.set(show.key, old);
      return old.node;
    }));
    keptChoosers.clear();
    if (keep && !check) {
      el.shows.querySelectorAll('.chooser').forEach((panel) => chooserOf.get(panel).compare());
      viewer.refresh();
    }
    if (shows.length <= visibleCount) return;

    const more = make('button', { type: 'button', className: 'more' });
    const labelMore = () => { more.textContent = `Show ${Math.min(pageSize, shows.length - visibleCount)} more`; };
    labelMore();
    // Adds only the new shows, so the ones already listed keep their open choosers. Any other change goes through
    // render(), which replaces this button along with the shows it was made for.
    more.addEventListener('click', () => {
      const added = shows.slice(visibleCount, visibleCount + pageSize).map(renderShow);
      const hadFocus = document.activeElement === more;
      visibleCount += pageSize;
      more.before(...added);
      if (shows.length > visibleCount) labelMore();
      else more.remove();
      showCount();
      if (hadFocus) {
        // Continue from the first new show.
        focusShow(added[0]);
      }
    });
    el.shows.append(more);
  }

  /** Lists these sections, without taking out ones already there, since that loses focus and side-scrolling. */
  function place(sections) {
    const wanted = new Set(sections);
    for (const node of [...el.shows.children]) if (!wanted.has(node)) node.remove();
    let at = el.shows.firstChild;
    for (const section of sections) {
      if (section === at) at = at.nextSibling;
      else el.shows.insertBefore(section, at);
    }
  }

  const settingFields = [
    {
      key: 'showPosterText', label: 'Show poster text', options: { FollowLanguages: 'Follow languages', TextlessFirst: 'Textless first' },
      help: 'Textless first gives each show a textless poster whenever one exists, while its seasons keep their titles. Textless artwork unlike every season\'s comes first. Only applies with Own show poster. Each show can override this.',
    },
    {
      key: 'lookalikes', label: 'Avoid lookalike posters', options: { AvoidSameArtwork: 'Avoid same artwork', AvoidSameImageOnly: 'Avoid same image only', Off: 'Off' },
      help: 'TMDB often holds one artwork in each language, textless or cropped differently. Avoid same artwork keeps those apart within a show when it can.',
    },
    { key: 'showPoster', label: 'Show poster', options: Object.fromEntries(Object.entries(showModes).filter(([value]) => value)), help: 'How the show poster relates to its main season. Each show can override this.' },
    {
      key: 'specialsPoster', label: 'Specials poster', options: { OwnPoster: 'Own poster', LeaveAlone: 'Main season\'s poster' },
      help: 'Own poster gives each show\'s specials season a poster unlike its others: TMDB\'s specials poster first. Clients otherwise show the main season\'s poster. Each show can override this.',
    },
    { key: 'splitSeasons', label: 'Split seasons', options: Object.fromEntries(Object.entries(splitPolicies).filter(([value]) => value)), help: 'What later parts use when they share a TMDB season or movie with an earlier part. Each show can override this.' },
    { key: 'posterLanguages', label: 'Poster languages', type: 'text', help: 'Comma-separated, best first. "none" means textless or unknown.' },
    { key: 'showPosterLanguages', label: 'Show poster languages', type: 'text', help: 'For the show\'s own poster. Empty uses the poster languages.' },
    { key: 'logoLanguages', label: 'Logo languages', type: 'text', help: 'Comma-separated, best first. Empty leaves logos alone.' },
    { key: 'minimumSeasonSharePercent', label: 'Season match threshold (%)', type: 'number', min: 51, max: 100, help: 'The share of an entry\'s episodes that must point at one TMDB season.' },
    { key: 'autoApply', label: 'Apply automatically', type: 'checkbox', help: 'Off: scans only plan. On: scans and detected changes apply their plan.' },
    { key: 'jellyfinUrl', label: 'Jellyfin URL', type: 'text', help: 'Only needed to upload own show posters to Jellyfin, for example http://jellyfin:8096.' },
    { key: 'jellyfinApiKey', label: 'Jellyfin API key', type: 'password', help: '' },
  ];

  async function openSettings() {
    const settings = await call('/settings');
    const inputs = {};
    const rows = settingFields.map((field) => {
      let input;
      if (field.options) {
        input = make('select', {});
        for (const [value, text] of Object.entries(field.options)) input.append(make('option', { value, textContent: text, selected: value === settings[field.key] }));
      } else if (field.type === 'checkbox') {
        input = make('input', { type: 'checkbox', checked: Boolean(settings[field.key]) });
      } else if (field.type === 'password') {
        input = make('input', { type: 'password', autocomplete: 'off', placeholder: settings.jellyfinApiKeySet ? 'Stored. Type a new key to replace it.' : 'Not set' });
      } else {
        input = make('input', { type: field.type, value: settings[field.key] ?? '', min: field.min ?? '', max: field.max ?? '' });
      }
      input.id = `setting-${field.key}`;
      inputs[field.key] = input;
      const help = field.key === 'jellyfinApiKey'
        ? (settings.jellyfinApiKeySet ? 'A key is stored. Leave this empty to keep it.' : 'Only needed to upload own show posters to Jellyfin.')
        : field.help;
      return make(
        'div',
        { className: `setting${field.type === 'checkbox' ? ' check' : ''}` },
        make('label', { htmlFor: input.id, textContent: field.label }),
        input,
        help ? make('p', { textContent: help }) : null,
      );
    });

    const clearKey = make('input', { type: 'checkbox', id: 'setting-clear-key' });
    const save = make('button', { type: 'button', className: 'primary', textContent: 'Save and scan' });
    const close = make('button', { type: 'button', textContent: 'Close' });
    save.addEventListener('click', () => run(async () => {
      const body = {};
      for (const field of settingFields) {
        const input = inputs[field.key];
        if (field.type === 'checkbox') body[field.key] = input.checked;
        else if (field.type === 'number') body[field.key] = Number(input.value);
        else body[field.key] = input.value;
      }
      body.clearJellyfinApiKey = clearKey.checked;
      await call('/settings', { method: 'PUT', json: body });
      el.summary.textContent = 'Saved. Scanning with the new settings… the first scan with lookalike checks can take a few minutes.';
      await reloadAfter('Settings saved.', true);
      el.settings.hidden = true;
      el.settingsToggle.ariaExpanded = 'false';
      el.summary.textContent = `Settings saved. ${el.summary.textContent}`;
    }, 'Saving settings…'));
    close.addEventListener('click', () => {
      el.settings.hidden = true;
      el.settingsToggle.ariaExpanded = 'false';
    });

    el.settings.replaceChildren(
      make('h2', { textContent: 'Settings' }),
      make('p', { textContent: 'These apply to every show. Newer Shoko web UIs also show them under the plugin\'s cog in Plugin Management, and saving there scans again within a few minutes.' }),
      make('div', { className: 'settings-grid' }, ...rows),
      settings.jellyfinApiKeySet
        ? make('div', { className: 'setting check' }, make('label', { htmlFor: clearKey.id, textContent: 'Remove the stored Jellyfin API key' }), clearKey)
        : null,
      make('div', { className: 'series-actions' }, save, close),
    );
    el.settings.hidden = false;
    el.settingsToggle.ariaExpanded = 'true';
  }

  el.settingsToggle.addEventListener('click', () => {
    if (!el.settings.hidden) {
      el.settings.hidden = true;
      el.settingsToggle.ariaExpanded = 'false';
      return;
    }
    run(openSettings, 'Loading settings…').then((ok) => { if (ok && plan) render(); });
  });

  const filterChanged = () => {
    visibleCount = pageSize;
    if (plan) render();
  };
  el.flagged.addEventListener('change', filterChanged);
  el.reason.addEventListener('change', filterChanged);
  el.search.addEventListener('input', filterChanged);
  el.retry.addEventListener('click', () => run(() => reload(), 'Loading…'));
  el.scan.addEventListener('click', () => run(() => reload(true), 'Scanning… the first scan checks posters for lookalikes, which can take a few minutes.'));
  el.logos.addEventListener('click', () => run(async () => {
    const result = await call('/logos/apply', { method: 'POST' });
    el.summary.textContent = `Logos: ${result.changed} set, ${result.kept} kept, ${result.failed} failed.`;
  }, 'Applying logos…'));
  confirmClick(
    el.apply,
    () => {
      const pending = plan
        ? plan.shows.flatMap((show) => show.series).filter((series) => series.action === 'SetPreferred').length + plan.shows.filter((show) => show.showPosterPending).length + plan.shows.filter((show) => show.specialsPosterPending).length
        : 0;
      return `Click again to apply ${pending} changes`;
    },
    () => apply(null, 'Applying every pending change… this can take several minutes.'),
  );

  run(() => reload(), 'Loading…');
})();
