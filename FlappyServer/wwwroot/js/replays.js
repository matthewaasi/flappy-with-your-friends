import { wingBeat } from './birds.js';
import { drawOverlay } from './render.js';
import { PHASE } from './sim.js';
import { WorldRenderer } from './world3d.js';

const $ = id => document.getElementById(`replays-${id}`);
const endpoint = '/api/admin/replays';
const modes = { easy: 'Solo Easy', hard: 'Solo Hard', quick: 'Quick Play', race: 'Private Race', endurance: 'Endurance', ranked: 'Ranked 1v1' };
const mix = (a, b, t) => a + (b - a) * t;

function timeLabel(seconds) {
  const whole = Math.floor(seconds);
  return `${Math.floor(whole / 60)}:${String(whole % 60).padStart(2, '0')}`;
}

function outcome(game) {
  if (game.status !== 'Forfeit') return game.status;
  const quitter = game.players.find(p => p.playerId === game.forfeitedPlayerId);
  return quitter ? `${quitter.name} forfeited` : 'Forfeit';
}

// Format 1 stores authoritative samples on simulation frames. Interpolate
// positions only. Scores, skins, collisions and pilot changes use their own tick.
export function replayScene(chunk, frame) {
  const frames = chunk.frames;
  let low = 0, high = frames.length - 1;
  while (low < high) {
    const mid = Math.floor((low + high + 1) / 2);
    if (frames[mid][0] > frame) high = mid - 1;
    else low = mid;
  }
  const [at, distance, firstPipe, pipeCount, pilotId, birds] = frames[low];
  const [until, nextDistance, , , , nextBirds] = frames[low + 1] ?? frames[low];
  const t = until > at ? Math.max(0, (frame - at) / (until - at)) : 0;
  const scroll = mix(distance, nextDistance, t);
  const pipes = Array.from({ length: pipeCount }, (_, i) => {
    const [x, y, gap] = chunk.pipes[firstPipe + i];
    return { X: x - scroll, GapY: y, Gap: gap };
  });
  const players = birds.map(([id, x, y, angle, score, death, flap, styleIndex]) => {
    const next = nextBirds.find(sample => sample[0] === id);
    const [skin, accessories, admin] = chunk.styles[styleIndex];
    const wingFrame = next && next[6] <= frame ? Math.max(flap, next[6]) : flap;
    return { id, x: mix(x + distance, next ? next[1] + nextDistance : x + distance, t),
      y: mix(y, next?.[2] ?? y, t), angle: mix(angle, next?.[3] ?? angle, t),
      score, dead: death >= 0 && death <= frame, flap: wingFrame < 0 ? null : wingFrame, skin, accessories, admin };
  });
  return { distance: scroll, pipes, pilotId, players };
}

export function createReplayPanel(request) {
  const library = $('library'), viewer = $('viewer');
  const list = $('list'), status = $('status'), viewStatus = $('view-status');
  const newer = $('newer'), older = $('older'), address = $('address');
  const seek = $('seek'), play = $('play'), restart = $('restart'), follow = $('follow');
  const speed = $('speed'), time = $('time');
  const motion = matchMedia('(prefers-reduced-motion: reduce)');
  let cursors = [null], nextCursor = null, filters = {}, searchTask;
  let session, renderer, overlayCtx, opener;

  async function search(nextFilters, nextCursors) {
    searchTask?.abort();
    const controller = searchTask = new AbortController();
    newer.disabled = older.disabled = true;
    status.textContent = 'Loading replays…';
    try {
      const { games, more, ipSearch } = await request(`${endpoint}/search`, {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, signal: controller.signal,
        body: JSON.stringify({ ...nextFilters, before: nextCursors.at(-1) }),
      });
      if (controller.signal.aborted) return;
      filters = nextFilters;
      cursors = nextCursors;
      address.disabled = !ipSearch;
      address.placeholder = ipSearch ? 'IPv4 or IPv6' : 'Disabled on this server';
      if (!ipSearch) address.value = '';
      nextCursor = more ? games.at(-1).id : null;
      const rows = games.map(game => {
        const row = document.createElement('li');
        const info = document.createElement('div');
        const title = document.createElement('strong');
        title.textContent = `${modes[game.mode] ?? game.mode} · ${new Date(game.startedUtc).toLocaleString()}`;
        const summary = document.createElement('p');
        const roster = game.players.map(p => `${p.name}${p.isNpc ? ' (NPC)' : p.guest ? ' (Guest)' : ''}`).join(', ');
        summary.textContent = `${roster} · ${timeLabel(game.lastFrame / game.tickRate)} · ${outcome(game)}`;
        const watch = document.createElement('button');
        watch.className = 'admin-button';
        watch.textContent = 'Watch replay';
        watch.setAttribute('aria-label', `Watch replay of ${roster}`);
        watch.disabled = game.lastChunk < 0;
        watch.onclick = () => openReplay(game.id, watch);
        info.append(title, summary);
        row.append(info, watch);
        return row;
      });
      list.replaceChildren(...rows);
      status.textContent = rows.length ? '' : 'No replays found.';
    } catch (error) {
      if (!controller.signal.aborted) status.textContent = error.message;
    } finally {
      if (!controller.signal.aborted) {
        newer.disabled = cursors.length === 1;
        older.disabled = nextCursor == null;
      }
    }
  }

  $('search').onsubmit = event => {
    event.preventDefault();
    search({ player: $('player').value.trim(), address: address.value.trim() }, [null]);
  };
  newer.onclick = () => search(filters, cursors.slice(0, -1));
  older.onclick = () => search(filters, [...cursors, nextCursor]);

  function stopPlayback(current) {
    current.playing = false;
    current.clock = null;
    ++current.revision;
    cancelAnimationFrame(current.animation);
    play.textContent = 'Play';
  }

  function closeViewer(restoreFocus = false) {
    if (session) {
      stopPlayback(session);
      clearTimeout(session.scrub);
      session.controller.abort();
      session = null;
    }
    viewer.hidden = true;
    library.hidden = false;
    if (restoreFocus) opener?.focus();
    opener = null;
  }

  $('back').onclick = () => closeViewer(true);

  async function openReplay(id, button) {
    closeViewer();
    opener = button;
    const current = session = { controller: new AbortController(), cached: new Map(), loading: new Map(), frame: 0, revision: 0 };
    library.hidden = true;
    viewer.hidden = false;
    $('back').focus();
    $('view-title').textContent = 'Replay';
    $('view-details').textContent = time.textContent = '';
    $('stage').hidden = true;
    seek.value = 0;
    play.disabled = restart.disabled = seek.disabled = speed.disabled = follow.disabled = true;
    $('follow-control').hidden = true;
    viewStatus.textContent = 'Loading replay…';
    try {
      const game = await request(`${endpoint}/${id}`, { signal: current.controller.signal });
      if (current !== session) return;
      if (game.format !== 1) throw new Error('This replay format is unavailable in this build.');
      current.game = game;
      current.names = new Map(game.players.map(p => [p.playerId, p.name]));
      $('view-title').textContent = modes[game.mode] ?? game.mode;
      $('view-details').textContent = `${new Date(game.startedUtc).toLocaleString()} · ${outcome(game)}`;
      follow.replaceChildren(new Option('Lead bird', 'lead'), ...game.players.map(p => new Option(p.name, String(p.playerId))));
      $('follow-control').hidden = game.mode === 'endurance' || game.players.length < 2;
      seek.max = game.lastFrame;
      speed.value = '1';
      renderer ??= new WorldRenderer($('world'));
      overlayCtx ??= $('overlay').getContext('2d');
      await jump(current, 0);
      if (current !== session) return;
      play.disabled = seek.disabled = game.lastFrame === 0;
      restart.disabled = speed.disabled = follow.disabled = false;
    } catch (error) {
      if (current === session) viewStatus.textContent = error.message;
    }
  }

  function loadChunk(current, index) {
    if (current.cached.has(index)) return Promise.resolve(current.cached.get(index));
    if (!current.loading.has(index)) {
      const load = request(`${endpoint}/${current.game.id}/chunks/${index}`, { signal: current.controller.signal })
        .then(chunk => {
          current.cached.set(index, chunk);
          while (current.cached.size > 4) current.cached.delete(current.cached.keys().next().value);
          return chunk;
        }).finally(() => current.loading.delete(index));
      current.loading.set(index, load);
    }
    return current.loading.get(index);
  }

  function chunkIndex(current, frame) {
    return Math.min(current.game.lastChunk, Math.floor(frame / current.game.chunkFrames));
  }

  function paint(current, chunk) {
    const { game, frame, names } = current;
    const { distance, pipes, pilotId, players } = replayScene(chunk, frame);
    const lead = players.find(p => String(p.id) === follow.value)
      ?? players.reduce((best, p) => !best || (p.dead === best.dead ? p.score > best.score : !p.dead) ? p : best, null);
    const cameraX = Math.max(distance - 900, (lead?.x ?? distance + 90) - 270);
    const scene = { distance, pipes, tuning: { pipeWidth: game.pipeWidth }, hideBird: true,
      timeSeconds: () => frame / game.tickRate, state: PHASE.Playing };
    const birds = players.map(p => ({
      Name: names.get(pilotId >= 0 ? pilotId : p.id) ?? 'Guest', Skin: p.skin, Admin: p.admin,
      ScreenX: p.x - cameraX, Y: p.y, Angle: p.angle, Dead: p.dead, Accessories: p.accessories,
      Wing: p.dead || motion.matches ? 0 : wingBeat(frame, p.flap),
    }));
    const crashes = chunk.impacts.flatMap(event => {
      const age = (frame - event.frame) / game.tickRate;
      return age < 0 || age >= 0.35 ? [] : [{ impact: event.impact, cameraX,
        pipeWidth: game.pipeWidth, progress: motion.matches ? 0.25 : age / 0.35 }];
    });
    const label = pilotId >= 0 ? `Pilot · ${names.get(pilotId) ?? 'Guest'}` : null;
    const width = $('world').width;
    $('stage').hidden = false;
    renderer.game(scene, width, cameraX, 'default', birds, { animateSun: !motion.matches });
    drawOverlay(overlayCtx, { ...scene, score: lead?.score ?? 0 }, label, birds, null, width,
      lead ? { delta: 0, progress: 1 } : null, crashes);
    seek.value = Math.floor(frame);
    time.textContent = `${timeLabel(frame / game.tickRate)} / ${timeLabel(game.lastFrame / game.tickRate)}`;
    seek.setAttribute('aria-valuetext', time.textContent);
  }

  async function jump(current, frame) {
    const revision = ++current.revision;
    const index = chunkIndex(current, frame);
    viewStatus.textContent = current.cached.has(index) ? '' : 'Loading replay…';
    try {
      const chunk = await loadChunk(current, index);
      if (session !== current || revision !== current.revision) return;
      current.frame = frame;
      viewStatus.textContent = '';
      paint(current, chunk);
      if (index < current.game.lastChunk) loadChunk(current, index + 1).catch(() => {});
    } catch (error) {
      if (session === current && revision === current.revision) viewStatus.textContent = error.message;
    }
  }

  function animate(current, now) {
    if (session !== current || !current.playing) return;
    const elapsed = current.clock == null ? 0 : Math.min(100, now - current.clock);
    current.clock = now;
    const frame = Math.min(current.game.lastFrame, current.frame + elapsed / 1000 * current.game.tickRate * Number(speed.value));
    const index = chunkIndex(current, frame);
    const chunk = current.cached.get(index);
    if (!chunk) {
      const revision = current.revision;
      current.clock = null;
      viewStatus.textContent = 'Loading replay…';
      loadChunk(current, index).then(() => {
        if (session === current && revision === current.revision) current.animation = requestAnimationFrame(now => animate(current, now));
      }).catch(error => {
        if (session !== current || revision !== current.revision) return;
        stopPlayback(current);
        viewStatus.textContent = error.message;
      });
      return;
    }
    current.frame = frame;
    viewStatus.textContent = '';
    paint(current, chunk);
    if (index !== current.prefetchedIndex && index < current.game.lastChunk) {
      current.prefetchedIndex = index;
      loadChunk(current, index + 1).catch(() => {});
    }
    if (frame < current.game.lastFrame) current.animation = requestAnimationFrame(now => animate(current, now));
    else stopPlayback(current);
  }

  play.onclick = async () => {
    const current = session;
    clearTimeout(current.scrub);
    if (current.playing) { stopPlayback(current); return; }
    if (current.frame >= current.game.lastFrame) {
      await jump(current, 0);
      if (session !== current || current.frame !== 0 || current.playing) return;
    }
    ++current.revision;
    current.playing = true;
    play.textContent = 'Pause';
    current.animation = requestAnimationFrame(now => animate(current, now));
  };
  function seekTo(frame, delay = 0) {
    const current = session;
    if (!current?.game) return;
    stopPlayback(current);
    clearTimeout(current.scrub);
    if (delay && !current.cached.has(chunkIndex(current, frame))) {
      current.scrub = setTimeout(() => jump(current, frame), delay);
    } else jump(current, frame);
  }
  seek.oninput = () => seekTo(Number(seek.value), 100);
  seek.onchange = () => seekTo(Number(seek.value));
  restart.onclick = () => seekTo(0);
  follow.onchange = () => {
    const chunk = session.cached.get(chunkIndex(session, session.frame));
    if (chunk) paint(session, chunk);
  };

  return {
    open() {
      closeViewer();
      search({ player: $('player').value.trim(), address: address.value.trim() }, [null]);
    },
    close() {
      searchTask?.abort();
      closeViewer();
      address.value = '';
      filters = {};
    },
  };
}
