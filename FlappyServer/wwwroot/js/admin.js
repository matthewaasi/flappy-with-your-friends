import { apiFetch } from './client-build.js';
import { WorldRenderer } from './world3d.js';
import { playerName, setPlayerName } from './player-name.js';
import { ACCESSORY_OPTIONS, drawBirdSprite } from './birds.js';

import { createAdminLoadout } from './admin-loadout.js';
import { createRankedHistory } from './ranked-history.js';
import { createReplayPanel } from './replays.js';

const $ = id => document.getElementById(id);
const jsonHeaders = { 'Content-Type': 'application/json' };

async function adminRequest(path, options) {
  const response = await apiFetch(path, options);
  const data = response.status === 204 ? null : await response.json().catch(() => null);
  if (response.ok) return data;
  const message = response.status === 401 || response.status === 403 ? 'Sign in as an admin.'
    : data?.error || data?.detail || 'The server could not complete the request.';
  throw Object.assign(new Error(message), { status: response.status });
}

function paintBird(canvas, skin, admin, accessories) {
  const ctx = canvas.getContext('2d');
  ctx.resetTransform();
  ctx.clearRect(0, 0, canvas.width, canvas.height);
  ctx.translate(canvas.width * 0.44, canvas.height * 0.52);
  const scale = canvas.height / 53;
  ctx.scale(scale, scale);
  drawBirdSprite(ctx, skin, admin, accessories);
}

export function initAdmin({ showAdmin, back, accountEdited, spectate, me, openChangelog }) {
  const userForm = $('admin-user-form');
  const userList = $('admin-user-list');
  const choices = $('admin-accessory-choices');
  const loadout = createAdminLoadout($('admin-equipped-slots'), $('admin-owned-items'),
    $('admin-bird-preview'), choices, updatePreview);
  const grantAdmin = $('admin-grant');
  const eloInput = $('admin-user-elo');
  const saveButtons = userForm.querySelectorAll('button[type=submit]');
  let savingUser = false;
  const xpInput = $('admin-user-xp');
  const coinsInput = $('admin-user-coins');
  const gamesPanel = $('admin-games');
  const gamesList = $('admin-games-list');
  const replays = createReplayPanel(adminRequest);
  const scoreInputs = { easy: $('admin-score-easy'), hard: $('admin-score-hard'), race: $('admin-score-race') };
  const banButton = $('btn-admin-ban');
  let page = 1, query = '';
  let users = [];
  let selectedUser = null;
  let searchId = 0;
  let scoreId = 0;
  let loadingGames = false;
  let displayedGames = '';
  let loadingOnlineUsers = false;
  const status = message => { $('admin-err').textContent = message; };
  const userDetail = user => `Lv ${user.level}${user.admin ? ' · Admin' : ''}${user.banned ? ' · Banned' : ''}`;

  function openPanel(panel) {
    ++searchId;
    if (panel === 'changelog') openChangelog();
    if (panel !== 'replays') replays.close();
    for (const name of ['gameplay', 'npcs', 'users', 'online-users', 'games', 'replays', 'changelog', 'audit', 'store', 'xp']) {
      $(`admin-${name}`).hidden = panel !== name;
      $(`btn-admin-${name}`).setAttribute('aria-pressed', String(panel === name));
    }
    status('');
  }

  const auditActions = {
    'PATCH /api/admin/store': 'Edit store or reward settings',
    'PUT /api/admin/store': 'Edit store prices',
    'PUT /api/admin/store/{id}': 'Edit store price',
    'PUT /api/admin/users': 'Edit player', 'POST /api/admin/admins': 'Grant admin',
    'POST /api/admin/users/ban': 'Change ban', 'PUT /api/admin/users/rating': 'Edit Elo',
    'PUT /api/admin/users/scores': 'Edit scores', 'POST /api/chat/delete': 'Delete chat message',
    'POST /api/chat/clear': 'Clear chat', 'POST /api/admin/changelog': 'Publish changelog',
    'PUT /api/admin/changelog/{id:long}': 'Edit changelog', 'DELETE /api/admin/changelog/{id:long}': 'Delete changelog',
    'PUT /api/admin/gameplay': 'Import gameplay settings', 'PUT /api/admin/gameplay/{mode}': 'Edit gameplay settings'
  };
  let auditCursors = [null], lastAuditId, auditRequest = 0;
  async function readAudit() {
    const request = ++auditRequest;
    const before = auditCursors.at(-1);
    try {
      const { entries, more } = await adminRequest('/api/admin/audit' + (before ? '?before=' + before : ''));
      if (request !== auditRequest || $('admin-audit').hidden) return;
      const rows = entries.map(entry => {
        const row = document.createElement('tr');
        for (const value of [new Date(entry.whenUtc).toLocaleString(), entry.actor, auditActions[entry.action] ?? entry.action, entry.target, entry.fields, entry.result]) {
          const cell = row.insertCell();
          cell.textContent = value || '—';
        }
        return row;
      });
      $('audit-entries').replaceChildren(...rows);
      lastAuditId = entries.at(-1)?.id;
      $('audit-newer').disabled = auditCursors.length === 1;
      $('audit-older').disabled = !more;
      status(rows.length ? '' : 'No admin actions recorded yet.');
    } catch (error) { if (request === auditRequest && !$('admin-audit').hidden) status(error.message); }
  }
  $('btn-admin-audit').onclick = () => { openPanel('audit'); auditCursors = [null]; readAudit(); };
  $('audit-refresh').onclick = () => { auditCursors = [null]; readAudit(); };
  $('audit-older').onclick = () => { if (lastAuditId) { auditCursors.push(lastAuditId); lastAuditId = null; readAudit(); } };
  $('audit-newer').onclick = () => { if (auditCursors.length > 1) { auditCursors.pop(); readAudit(); } };
  $('btn-admin-changelog').addEventListener('click', () => openPanel('changelog'));
  $('btn-admin-replays').addEventListener('click', () => { openPanel('replays'); replays.open(); });

  const storeItems = $('store-items');
  let savedStoreOrders = {};
  function changedOrders() {
    const changes = {};
    for (const group of storeItems.querySelectorAll('[data-store-category]')) {
      const category = group.dataset.storeCategory;
      const expected = savedStoreOrders[category];
      const itemIds = Array.from(group.children, row => row.dataset.item);
      if (itemIds.some((id, index) => id !== expected[index])) changes[category] = { expected, itemIds };
    }
    return changes;
  }
  function markOrderChanges() {
    for (const group of storeItems.children) {
      const list = group.querySelector('[data-store-category]');
      Array.from(list.children).forEach((row, i) =>
        row.classList.toggle('is-edited', savedStoreOrders[list.dataset.storeCategory][i] !== row.dataset.item));
    }
  }
  const preview = $('store-preview');
  let storeRenderer, previewItem, previewFrame;
  function showStorePreview(item) {
    previewItem = item;
    preview.querySelector('figcaption').textContent = item.name;
    if (previewFrame) return;
    const draw = now => {
      previewFrame = 0;
      if (!preview.getClientRects().length) return;
      storeRenderer ??= new WorldRenderer(preview.querySelector('canvas'));
      const theme = previewItem.slot === 'theme' ? previewItem.id : 'classic';
      const reduced = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
      storeRenderer.drawPreview('default', false, previewItem.accessory, theme, reduced ? 0 : now);
      if (!reduced) previewFrame = requestAnimationFrame(draw);
    };
    previewFrame = requestAnimationFrame(draw);
  }

  function moveStoreRow(group, row, before) {
    if (before === row || row.nextElementSibling === before) return;
    const animate = !window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    const positions = animate ? Array.from(group.children, el => [el, el.getBoundingClientRect().top]) : [];
    group.insertBefore(row, before);
    for (const [el, top] of positions) {
      if (el.classList.contains('dragging')) continue;
      el.getAnimations().forEach(animation => animation.cancel());
      const delta = top - el.getBoundingClientRect().top;
      if (delta) el.animate([{ transform: `translateY(${delta}px)` }, { transform: 'none' }],
        { duration: 180, easing: 'ease-out' });
    }
    storeItems.dispatchEvent(new Event('input', { bubbles: true }));
  }

  function reorderHandle(row, group, item) {
    const handle = document.createElement('button');
    handle.type = 'button';
    handle.className = 'store-grip';
    handle.textContent = '⠿';
    handle.title = 'Drag to reorder ' + item.name + ' or use the up and down arrow keys';
    handle.setAttribute('aria-label', handle.title);
    handle.onkeydown = event => {
      if (!['ArrowUp', 'ArrowDown'].includes(event.key)) return;
      event.preventDefault();
      const up = event.key === 'ArrowUp';
      const next = up ? row.previousElementSibling : row.nextElementSibling;
      if (!next) return;
      moveStoreRow(group, row, up ? next : next.nextElementSibling);
      handle.focus();
    };
    handle.onpointerdown = event => {
      if (event.button !== 0 || !event.isPrimary) return;
      event.preventDefault();
      const id = event.pointerId;
      const start = row.getBoundingClientRect();
      const grabX = event.clientX - start.left, grabY = event.clientY - start.top;
      const originalNext = row.nextElementSibling;
      const panel = $('admin');
      let x = event.clientX, y = event.clientY, frame;
      row.getAnimations().forEach(animation => animation.cancel());
      row.classList.add('dragging');
      group.setPointerCapture(id);

      const position = () => {
        const bounds = group.getBoundingClientRect();
        const top = Math.min(bounds.bottom - row.offsetHeight, Math.max(bounds.top, y - grabY));
        const middle = top + row.offsetHeight / 2;
        const before = Array.from(group.children).find(el =>
          el !== row && middle < bounds.top + el.offsetTop + el.offsetHeight / 2) ?? null;
        moveStoreRow(group, row, before);
        row.style.transform = `translate(${x - grabX - bounds.left}px, ${top - bounds.top - row.offsetTop}px)`;
      };
      const tick = () => {
        const bounds = panel.getBoundingClientRect();
        if (y < bounds.top + 40) panel.scrollTop -= 8;
        else if (y > bounds.bottom - 40) panel.scrollTop += 8;
        position();
        frame = requestAnimationFrame(tick);
      };
      frame = requestAnimationFrame(tick);
      group.onpointermove = move => {
        if (move.pointerId !== id) return;
        x = move.clientX;
        y = move.clientY;
        position();
      };
      group.onpointercancel = () => moveStoreRow(group, row, originalNext);
      group.onlostpointercapture = () => {
        cancelAnimationFrame(frame);
        const release = row.style.transform;
        row.style.transform = '';
        row.classList.remove('dragging');
        if (release && !window.matchMedia('(prefers-reduced-motion: reduce)').matches)
          row.animate([{ transform: release }, { transform: 'none' }], { duration: 150, easing: 'ease-out' });
        group.onpointermove = group.onpointercancel = group.onlostpointercapture = null;
      };
    };
    return handle;
  }

  function storeRow(item, group) {
    const row = document.createElement('div');
    row.className = 'store-item';
    row.dataset.item = item.id;
    const label = document.createElement(item.isStoreItem ? 'label' : 'span');
    label.className = 'admin-control';
    label.textContent = item.name + (item.isStoreItem ? ' (coins)' : ' (free)');
    if (item.isStoreItem) {
      const input = document.createElement('input');
      Object.assign(input, { type: 'number', min: '0', max: '2147483647', step: '1', required: true,
        name: item.id, defaultValue: item.price });
      label.append(input);
    }
    const show = document.createElement('button');
    show.type = 'button';
    show.className = 'admin-button store-look';
    show.textContent = 'Preview';
    show.setAttribute('aria-label', 'Preview ' + item.name);
    show.onclick = () => showStorePreview(item);
    row.append(reorderHandle(row, group, item), label, show);
    return row;
  }
  function renderStoreItems({ items }) {
    savedStoreOrders = {};
    storeItems.replaceChildren();
    for (const [category, title] of [['hats', 'Hats'], ['glasses', 'Glasses'], ['handhelds', 'Hand-held items'], ['trails', 'Trails'], ['themes', 'Themes']]) {
      const group = document.createElement('fieldset');
      const legend = document.createElement('legend');
      legend.textContent = title;
      const rows = document.createElement('div');
      rows.className = 'store-item-list';
      rows.dataset.storeCategory = category;
      const categoryItems = items.filter(i => i.category === category);
      savedStoreOrders[category] = categoryItems.map(item => item.id);
      rows.append(...categoryItems.map(item => storeRow(item, rows)));
      group.append(legend, rows);
      storeItems.append(group);
    }
    const item = items.find(i => i.id === previewItem?.id) ?? items[0];
    if (item) showStorePreview(item);
  }

  function renderRewards(container, rewards) {
    container.replaceChildren();
    for (const name of new Set(rewards.map(f => f.group))) {
      const section = document.createElement('fieldset');
      const legend = document.createElement('legend');
      legend.textContent = name;
      section.append(legend);
      for (const field of rewards.filter(f => f.group === name)) {
        const label = document.createElement('label');
        label.className = 'admin-control';
        label.textContent = field.label;
        const input = document.createElement('input');
        input.name = field.key;
        if (field.key === 'coinStoreEnabled') {
          input.type = 'checkbox';
          input.defaultChecked = field.value === 1;
        } else {
          Object.assign(input, { type: 'number', min: field.min, max: field.max, step: field.step,
            required: !field.optional, defaultValue: field.optional && field.value === 0 ? '' : field.value });
        }
        if (field.optional) input.placeholder = 'No sale';
        label.append(input);
        section.append(label);
      }
      container.append(section);
    }
  }

  function bindCatalogForm(form, render, successMessage) {
    const save = form.querySelector('[type="submit"]');
    const editsItems = form === $('store-form');
    let writing = false, visit = 0, owner, stale = false;
    const visible = () => !form.closest('[hidden]');
    function valueOf(input) {
      if (input.type === 'checkbox') return Number(input.checked);
      return !input.required && input.value === '' && !input.validity.badInput ? 0 : input.valueAsNumber;
    }
    const savedValue = input => Number(input.type === 'checkbox' ? input.defaultChecked : input.defaultValue);
    const changedInputs = () => Array.from(form.querySelectorAll('input'))
      .filter(input => valueOf(input) !== savedValue(input));

    function update() {
      const inputs = changedInputs();
      for (const input of form.querySelectorAll('input')) input.classList.toggle('is-edited', inputs.includes(input));
      const dirty = inputs.length > 0 || (editsItems && Object.keys(changedOrders()).length > 0);
      if (editsItems) markOrderChanges();
      form.classList.toggle('has-edits', dirty);
      save.disabled = writing || !dirty || !form.checkValidity();
    }
    form.oninput = update;
    form.onsubmit = async event => {
      event.preventDefault();
      if (save.disabled || writing) return;
      const changed = changedInputs();
      const orders = editsItems ? changedOrders() : {};
      const values = Object.fromEntries(changed.map(input => [input.name, editsItems
        ? { price: input.valueAsNumber, expectedPrice: Number(input.defaultValue) }
        : { value: valueOf(input), expected: savedValue(input) }]));
      writing = true;
      form.inert = true;
      save.disabled = true;
      status('');
      try {
        await adminRequest('/api/admin/store', { method: 'PATCH', headers: jsonHeaders,
          body: JSON.stringify(editsItems ? { prices: values, orders } : { [form.id === 'packs-form' ? 'packs' : 'rewards']: values }) });
        for (const input of changed) {
          if (input.type === 'checkbox') input.defaultChecked = input.checked;
          else input.defaultValue = input.value;
        }
        for (const [category, order] of Object.entries(orders)) savedStoreOrders[category] = order.itemIds;
        if (visible()) status(successMessage);
      } catch (error) {
        stale = error.status === 409;
        if (visible()) status(stale ? 'Another admin changed these settings. Reopen this section to load the saved values.' : error.message);
      } finally {
        writing = false;
        form.inert = false;
        update();
      }
    };

    return async () => {
      const request = ++visit;
      if (writing || (!stale && owner === me() && form.classList.contains('has-edits'))) return;
      // A failed refresh must not leave editable controls backed by an old snapshot.
      form.inert = true;
      save.disabled = true;
      try {
        const catalog = await adminRequest('/api/admin/store', { cache: 'no-store' });
        if (request !== visit || !visible()) return;
        render(catalog);
        owner = me();
        stale = false;
        form.inert = false;
        update();
      } catch (error) {
        if (request === visit && visible()) status(error.message);
      }
    };
  }

  const loadItems = bindCatalogForm($('store-form'), renderStoreItems, 'Item changes saved.');
  const loadCoins = bindCatalogForm($('coins-form'), ({ rewards }) =>
    renderRewards($('coins-fields'), rewards.filter(f => !f.key.endsWith('Xp'))), 'Coin settings saved.');
  const loadXp = bindCatalogForm($('xp-form'), ({ rewards }) =>
    renderRewards($('xp-fields'), rewards.filter(f => f.key.endsWith('Xp'))), 'XP rewards saved.');
  const loadPacks = bindCatalogForm($('packs-form'), ({ packFields }) =>
    renderRewards($('packs-fields'), packFields), 'Coin packs saved.');

  let storeSection = 'items';
  const storeSections = { items: loadItems, coins: loadCoins, packs: loadPacks };
  function openStore(section = storeSection) {
    storeSection = section;
    openPanel('store');
    for (const key of Object.keys(storeSections)) {
      const tab = $('btn-store-' + key);
      tab.setAttribute('aria-pressed', String(key === section));
      $(tab.getAttribute('aria-controls')).hidden = key !== section;
    }
    if (section === 'items' && previewItem) showStorePreview(previewItem);
    storeSections[section]();
  }
  for (const key of Object.keys(storeSections)) $('btn-store-' + key).onclick = () => openStore(key);
  $('btn-admin-store').onclick = () => openStore();
  $('btn-admin-xp').onclick = () => { openPanel('xp'); loadXp(); };

  function bindSettings(panel) {
    const npcs = panel === 'npcs';
    const modePicker = npcs ? null : $('admin-game-mode');
    const gameplayForm = $(`admin-${panel}-form`);
    const gameplayFields = $(`admin-${panel}-fields`);
    const saveSettings = $(`btn-admin-save-${panel}`);
    const exportSettings = $(`btn-export-${panel}`);
    const importSettings = $(`btn-import-${panel}`);
    const settingsFile = $(`${panel}-file`);
    const loadDefaults = $(`btn-admin-reset-${panel}`);
    const currentMode = () => npcs ? 'npcs' : modePicker.value;
    const status = message => { if (!$(`admin-${panel}`).hidden) $('admin-err').textContent = message; };
    let profiles, defaults, fields, loading = false;

    const controls = () => gameplayFields.querySelectorAll('input, textarea');
    const readValue = input => input.type === 'checkbox' ? input.checked
      : input.type === 'number' ? input.valueAsNumber : input.value;

    function updateGameplayEdits() {
      let dirty = false;
      for (const input of controls()) {
        const value = readValue(input);
        const changed = value !== profiles[currentMode()][input.name];
        input.classList.toggle('is-edited', changed);
        dirty ||= changed;
      }
      gameplayForm.classList.toggle('has-edits', dirty);
    }
    gameplayFields.addEventListener('input', updateGameplayEdits);

    function renderSettings(values) {
      gameplayFields.replaceChildren();
      const endurance = currentMode() === 'endurance';
      if (!npcs) $('admin-gameplay-hint').textContent = endurance
        ? 'Changes apply to new runs. Endurance uses a fixed difficulty.' : 'Changes apply to new runs.';
      const groups = new Map();
      for (const field of fields) {
        if (endurance && field.ramp) continue;
        let group = groups.get(field.group);
        if (!group) {
          group = document.createElement('fieldset');
          const legend = document.createElement('legend');
          legend.textContent = field.group;
          group.append(legend);
          groups.set(field.group, group);
          gameplayFields.append(group);
        }
        const label = document.createElement('label');
        label.className = 'admin-control';
        label.textContent = field.label;
        const input = document.createElement(field.key === 'names' ? 'textarea' : 'input');
        input.name = field.key;
        if (field.key === 'names') {
          input.rows = 7;
          input.required = true;
          input.maxLength = 4096;
          input.value = values[field.key];
        } else if (field.toggle) {
          input.type = 'checkbox';
          input.checked = values[field.key];
        } else {
          input.type = 'number';
          input.min = field.min;
          input.max = field.max;
          input.step = field.integer ? '1' : 'any';
          input.required = true;
          input.value = values[field.key];
        }
        label.append(input);
        group.append(label);
      }
      updateGameplayEdits();
    }

    function settingsBusy(busy) {
      if (modePicker) modePicker.disabled = busy;
      for (const control of [saveSettings, loadDefaults, exportSettings, importSettings]) control.disabled = busy;
    }

    async function loadSettings() {
      if (loading) return;
      loading = true;
      settingsBusy(true);
      gameplayFields.replaceChildren();
      updateGameplayEdits();
      status('Loading game settings…');
      try {
        const data = await adminRequest('/api/admin/gameplay');
        profiles = npcs ? { npcs: data.npcs } : data.modes;
        defaults = npcs ? { npcs: data.npcDefaults } : data.defaults;
        fields = npcs ? data.npcFields : data.fields;
        renderSettings(profiles[currentMode()]);
        settingsBusy(false);
        status('');
      } catch (error) { status(error.message); }
      finally { loading = false; }
    }

    exportSettings.addEventListener('click', async () => {
      settingsBusy(true);
      try {
        const saved = await adminRequest('/api/admin/gameplay', { cache: 'no-store' });
        const file = new Blob([JSON.stringify(npcs ? { npcs: saved.npcs } : { modes: saved.modes }, null, 2)], { type: 'application/json' });
        const link = document.createElement('a');
        link.href = URL.createObjectURL(file);
        link.download = npcs ? 'flappy-npc-settings.json' : 'flappy-game-settings.json';
        document.body.append(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(link.href), 1000);
        status(npcs ? 'Exported NPC settings.' : 'Exported saved settings for all modes.');
      } catch (error) { status(error.message); }
      finally { settingsBusy(false); }
    });

    importSettings.addEventListener('click', () => settingsFile.click());
    settingsFile.addEventListener('change', async () => {
      const file = settingsFile.files[0];
      settingsFile.value = '';
      if (!file || !confirm(npcs ? 'Replace the saved NPC settings with this file?' : 'Replace the saved game settings for all modes with this file?')) return;
      settingsBusy(true);
      try {
        const imported = JSON.parse(await file.text());
        if (npcs ? !imported?.npcs : !imported?.modes) throw new Error(npcs ? 'Choose a file containing NPC settings.' : 'Choose a file containing game modes.');
        const data = await adminRequest(npcs ? '/api/admin/gameplay/npcs' : '/api/admin/gameplay', {
          method: 'PUT', headers: jsonHeaders, body: JSON.stringify(npcs ? imported.npcs : { modes: imported.modes }),
        });
        profiles = npcs ? { npcs: data } : data.modes;
        renderSettings(profiles[currentMode()]);
        status(npcs ? 'Imported NPC settings.' : 'Imported game settings.');
      } catch (error) { status(error.message); }
      finally { settingsBusy(false); }
    });

    modePicker?.addEventListener('change', () => {
      if (profiles) renderSettings(profiles[currentMode()]);
      status('');
    });
    loadDefaults.addEventListener('click', () => {
      renderSettings(defaults[currentMode()]);
      status('Defaults loaded. Save Settings to apply them.');
    });
    gameplayForm.addEventListener('submit', async event => {
      event.preventDefault();
      const mode = currentMode();
      const tuning = { ...profiles[mode] };
      for (const input of controls())
        tuning[input.name] = readValue(input);
      settingsBusy(true);
      try {
        profiles[mode] = await adminRequest(`/api/admin/gameplay/${mode}`, {
          method: 'PUT', headers: jsonHeaders, body: JSON.stringify(tuning),
        });
        renderSettings(profiles[mode]);
        status(mode === 'npcs' ? 'NPC settings saved.' : 'Settings saved for new runs.');
      } catch (error) { status(error.message); }
      finally { settingsBusy(false); }
    });

    $(`btn-admin-${panel}`).addEventListener('click', () => {
      openPanel(panel);
      if (!profiles) loadSettings();
    });
    return loadSettings;
  }

  const loadGameSettings = bindSettings('gameplay');
  const loadNpcSettings = bindSettings('npcs');

  function selectedAccessories() {
    let flags = 0;
    for (const input of choices.querySelectorAll('input:checked')) flags |= Number(input.value);
    return flags;
  }

  function updatePreview() {
    if (!selectedUser) return;
    const admin = grantAdmin.checked;
    const skin = loadout.preview(admin, selectedAccessories());
    for (const option of choices.querySelectorAll('label')) {
      const flag = Number(option.querySelector('input').value);
      // Full-replacement accessories (Liopleurodon) no longer transform the
      // user's bird on their own — the option previews the skin it unlocks.
      const unlock = ACCESSORY_OPTIONS.find(entry => entry.flag === flag);
      paintBird(option.querySelector('canvas'), unlock?.skin ?? skin, false, flag);
    }
  }

  const rankedHistory = createRankedHistory($('admin-ranked-history'), '/api/admin/users/ranked-history');

  function updateUserEdits() {
    let dirty = false;
    for (const field of userForm.querySelectorAll('input, select')) {
      let changed;
      if (field.type === 'checkbox') changed = field.checked !== field.defaultChecked;
      else if (field.tagName === 'SELECT') changed = field.value !== field.dataset.saved;
      else changed = field.value !== field.defaultValue || field.validity.badInput;
      changed = !!selectedUser && !field.disabled && changed;
      field.classList.toggle('is-edited', changed);
      dirty ||= changed;
    }
    userForm.classList.toggle('has-edits', dirty);
  }
  userForm.addEventListener('input', updateUserEdits);
  userForm.addEventListener('change', updateUserEdits);

  async function loadScores(name) {
    const id = ++scoreId;
    eloInput.value = '';
    eloInput.disabled = true;
    for (const input of Object.values(scoreInputs)) { input.disabled = true; input.value = ''; }
    for (const button of saveButtons) button.disabled = true;
    updateUserEdits();
    try {
      const scores = await adminRequest('/api/admin/users/scores?name=' + encodeURIComponent(name));
      if (id !== scoreId || selectedUser?.name !== name) return;
      for (const [key, input] of Object.entries(scoreInputs)) { input.disabled = false; input.defaultValue = input.value = scores[key] ?? ''; }
      eloInput.defaultValue = eloInput.value = scores.rating;
      eloInput.disabled = false;
      updateUserEdits();
      for (const button of saveButtons) button.disabled = false;
    } catch (error) { if (id === scoreId) status(error.message); }
  }

  function selectUser(user) {
    ++scoreId;
    if (user?.name !== selectedUser?.name) {
      if (user) rankedHistory.open(user.name);
      else rankedHistory.reset();
    }
    selectedUser = user;
    for (const button of userList.querySelectorAll('button')) {
      button.setAttribute('aria-pressed', String(button.dataset.name === user?.name));
    }
    $('admin-select-hint').hidden = !!user;
    userForm.hidden = !user;
    if (!user) {
      for (const input of Object.values(scoreInputs)) { input.disabled = true; input.value = ''; }
      for (const button of saveButtons) button.disabled = true;
      return;
    }
    setPlayerName($('admin-edit-name'), user.name, user.admin);
    $('admin-user-newname').defaultValue = $('admin-user-newname').value = user.name;
    $('admin-edit-summary').textContent = `Level ${user.level} · ${user.xp.toLocaleString()} XP${user.banned ? ' · Banned' : ''}`;
    xpInput.defaultValue = xpInput.value = String(user.xp);
    coinsInput.defaultValue = coinsInput.value = String(user.wallet.coins);
    grantAdmin.defaultChecked = grantAdmin.checked = user.admin;
    grantAdmin.disabled = user.admin && me?.().toLowerCase() === user.name.toLowerCase();
    $('admin-grant-label').textContent = 'Admin access';
    // Banning yourself is rejected server-side; don't even offer it.
    banButton.disabled = false;
    banButton.hidden = me?.().toLowerCase() === user.name.toLowerCase();
    banButton.textContent = user.banned ? 'Unban user' : 'Ban user';
    for (const input of choices.querySelectorAll('input')) input.defaultChecked = input.checked = Boolean(user.accessories & Number(input.value));
    loadout.selectUser(user);
    updatePreview();
    loadScores(user.name);
  }

  async function openUser(name) {
    selectUser(null);
    const selection = ++searchId;
    status('Loading user…');
    try {
      const profile = await adminRequest('/api/admin/users/profile?name=' + encodeURIComponent(name));
      if (selection !== searchId) return;
      selectUser(profile);
      status('');
      userForm.scrollIntoView({ block: 'nearest' });
    } catch (error) { if (selection === searchId) status(error.message); }
  }

  async function loadUsers(targetPage, selectedName) {
    const id = ++searchId;
    $('btn-admin-prev').disabled = $('btn-admin-next').disabled = true;
    userList.replaceChildren();
    users = [];
    selectUser(null);
    status('Loading users…');
    try {
      const params = new URLSearchParams({ q: query, page: targetPage });
      const [data] = await Promise.all([adminRequest('/api/admin/users?' + params), loadout.load(adminRequest)]);
      if (id !== searchId) return;
      page = data.page;
      users = data.users;
      $('admin-page').textContent = `Page ${page} of ${data.pages} · ${data.total} users`;
      $('btn-admin-prev').disabled = page <= 1;
      $('btn-admin-next').disabled = page >= data.pages;
      for (const user of users) {
        const row = document.createElement('li');
        const button = document.createElement('button');
        const name = document.createElement('strong');
        const detail = document.createElement('span');
        button.type = 'button';
        button.dataset.name = user.name;
        button.setAttribute('aria-pressed', 'false');
        setPlayerName(name, user.name, user.admin);
        detail.textContent = userDetail(user);
        button.append(name, detail);
        button.addEventListener('click', () => openUser(button.dataset.name));
        row.append(button);
        userList.append(row);
      }
      status(data.total ? '' : 'No users match your search.');
      if (selectedName) await openUser(selectedName);
    } catch (error) {
      if (id === searchId) status(error.message);
    }
  }

  for (const { flag, name } of ACCESSORY_OPTIONS) {
    const label = document.createElement('label');
    const input = document.createElement('input');
    const canvas = document.createElement('canvas');
    input.type = 'checkbox';
    input.value = flag;
    canvas.width = 138;
    canvas.height = 108;
    canvas.setAttribute('aria-hidden', 'true');
    label.append(canvas, input, name);
    choices.append(label);
  }
  choices.addEventListener('change', updatePreview);
  grantAdmin.addEventListener('change', updatePreview);
  userForm.addEventListener('submit', async event => {
    event.preventDefault();
    if (!selectedUser || eloInput.disabled || savingUser) return;
    const name = selectedUser.name;
    const edit = { name, grantAdmin: grantAdmin.checked, accessories: selectedAccessories(), appearance: loadout.changes() };
    // A changed username rides along on the same save: the server renames the
    // account and carries its scores, stats, settings, ratings and chat
    // history across before applying the rest of the edit.
    if (selectedUser.admin && !grantAdmin.checked) edit.revokeAdmin = true;
    const wanted = $('admin-user-newname').value.trim();
    if (wanted && wanted.toLowerCase() !== name.toLowerCase()) edit.newName = wanted;
    if (xpInput.value !== xpInput.defaultValue) {
      const xp = xpInput.valueAsNumber;
      if (!Number.isSafeInteger(xp) || xp < 0) {
        status('Enter a non-negative whole XP total up to 9,007,199,254,740,991.');
        return;
      }
      edit.xp = xp;
    }
    if (eloInput.value !== eloInput.defaultValue) edit.rating = eloInput.valueAsNumber;
    if (coinsInput.value !== coinsInput.defaultValue) {
      edit.coins = coinsInput.valueAsNumber;
      edit.expectedCoins = Number(coinsInput.defaultValue);
    }
    for (const [key, input] of Object.entries(scoreInputs)) {
      if (input.value === input.defaultValue) continue;
      (edit.scores ??= {})[key] = input.value === '' ? null : input.valueAsNumber;
    }
    savingUser = true;
    userForm.inert = true;
    for (const button of saveButtons) button.disabled = true;
    try {
      const updated = await adminRequest('/api/admin/users', {
        method: 'PUT', headers: jsonHeaders,
        body: JSON.stringify(edit),
      });
      const renamed = updated.name !== name;
      users = users.map(user => user.name === name ? updated : user);
      const button = [...userList.querySelectorAll('button')].find(b => b.dataset.name === name);
      if (button) {
        button.dataset.name = updated.name;
        setPlayerName(button.firstElementChild, updated.name, updated.admin);
        button.lastElementChild.textContent = userDetail(updated);
      }
      if (selectedUser?.name === name) selectUser(updated);
      accountEdited(name);
      if (renamed) accountEdited(updated.name);
      status(renamed ? `Renamed ${name} to ${updated.name}.` : `Saved changes for ${name}.`);
    } catch (error) { status(error.message); }
    finally {
      savingUser = false;
      userForm.inert = false;
      for (const button of saveButtons) button.disabled = eloInput.disabled || !selectedUser;
    }
  });

  banButton.addEventListener('click', async () => {
    if (!selectedUser) return;
    const user = selectedUser;
    const banning = !user.banned;
    if (!confirm(banning
      ? `Ban ${user.name}? They will be signed out everywhere and cannot sign back in.`
      : `Let ${user.name} sign in again?`)) return;
    banButton.disabled = true;
    try {
      await adminRequest('/api/admin/users/ban', {
        method: 'POST', headers: jsonHeaders,
        body: JSON.stringify({ name: user.name, banned: banning }),
      });
      user.banned = banning;
      const listed = users.find(item => item.name === user.name);
      if (listed) listed.banned = banning;
      const button = [...userList.querySelectorAll('button')].find(b => b.dataset.name === user.name);
      if (button) button.lastElementChild.textContent = userDetail(user);
      if (selectedUser?.name !== user.name) return;
      selectedUser.banned = banning;
      $('admin-edit-summary').textContent = `Level ${user.level} · ${user.xp.toLocaleString()} XP${user.banned ? ' · Banned' : ''}`;
      banButton.textContent = banning ? 'Unban user' : 'Ban user';
      status(banning ? `${user.name} is banned.` : `${user.name} can sign in again.`);
    } catch (error) { if (selectedUser?.name === user.name) status(error.message); }
    finally { if (selectedUser?.name === user.name) banButton.disabled = false; }
  });

  $('admin-search').addEventListener('submit', event => {
    event.preventDefault();
    query = $('admin-search-name').value.trim();
    loadUsers(1);
  });
  $('btn-admin-prev').addEventListener('click', () => loadUsers(page - 1));
  $('btn-admin-next').addEventListener('click', () => loadUsers(page + 1));
  $('btn-admin-users').addEventListener('click', () => {
    openPanel('users');
    loadUsers(page);
  });
  function renderGames(games) {
    const signature = JSON.stringify(games);
    if (signature === displayedGames) return;
    displayedGames = signature;
    const focused = document.activeElement?.dataset?.gameId;
    gamesList.replaceChildren(...games.map(game => {
      const item = document.createElement('li');
      const toolbar = document.createElement('div');
      toolbar.className = 'admin-toolbar';
      const title = document.createElement('h3');
      const solo = game.mode === 'easy' || game.mode === 'hard';
      title.textContent = solo ? (game.mode === 'hard' ? 'Solo Hard' : 'Solo Easy')
        : game.ranked ? 'Ranked 1v1' : game.mode === 'endurance' ? 'Endurance Co-op' : 'Unranked Race';
      toolbar.append(title);
      // Solo runs spectate like any lobby: the server replays the live run to
      // the observer socket (main.js branches on the "solo-" id prefix).
      const button = document.createElement('button');
      button.className = 'admin-button admin-primary';
      button.type = 'button';
      button.textContent = 'Spectate';
      button.dataset.gameId = game.id;
      button.setAttribute('aria-label', `Spectate ${title.textContent} with ${game.players.map(p => p.name).join(', ')}`);
      button.addEventListener('click', () => spectate(game));
      toolbar.append(button);

      const details = document.createElement('p');
      details.textContent = solo ? 'In progress' :
        [game.inProgress ? 'In progress' : 'Waiting for a round', game.private ? 'Private lobby' : '',
          `${game.players.length} in lobby`].filter(Boolean).join(' · ');
      const names = document.createElement('ul');
      names.className = 'admin-game-players';
      for (const player of game.players) {
        const entry = document.createElement('li');
        entry.append(playerName(player.name, player.admin), player.spectator ? ' · Spectator' : '');
        names.append(entry);
      }
      item.append(toolbar, details, names);
      return item;
    }));
    if (focused) [...gamesList.querySelectorAll('button')]
      .find(button => button.dataset.gameId === focused)?.focus({ preventScroll: true });
  }

  async function loadGames() {
    if ($('admin').hidden || gamesPanel.hidden || loadingGames) return;
    loadingGames = true;
    const note = $('admin-games-status');
    if (!displayedGames) note.textContent = 'Loading games…';
    try {
      const { games } = await adminRequest('/api/admin/games', { cache: 'no-store' });
      if ($('admin').hidden || gamesPanel.hidden) return;
      renderGames(games);
      note.textContent = games.length ? '' : 'No games or lobbies are active.';
    } catch (error) {
      displayedGames = '';
      gamesList.replaceChildren();
      note.textContent = error.message;
    } finally { loadingGames = false; }
  }

  $('btn-admin-games').addEventListener('click', () => {
    openPanel('games');
    loadGames();
  });
  const onlinePanel = $('admin-online-users');
  const onlineList = $('admin-online-users-list');
  const onlineStatus = $('admin-online-users-status');
  const onlineVisible = () => !$('admin').hidden && !onlinePanel.hidden;

  async function loadOnlineUsers() {
    if (!onlineVisible() || loadingOnlineUsers) return;
    loadingOnlineUsers = true;
    try {
      const { users, admins = [] } = await adminRequest('/api/admin/online-users', { cache: 'no-store' });
      if (!onlineVisible()) return;
      const existing = [...onlineList.querySelectorAll('button')];
      onlineStatus.textContent = users.length ? '' : 'No signed-in users are online.';
      if (users.length === existing.length && users.every((name, i) =>
        existing[i].textContent === name && existing[i].classList.contains('admin-name') === admins.includes(name))) return;
      onlineList.replaceChildren(...users.map(name => {
        const item = document.createElement('li');
        const link = document.createElement('button');
        link.type = 'button';
        link.className = 'name-link';
        setPlayerName(link, name, admins.includes(name));
        link.addEventListener('click', () => {
          openPanel('users');
          query = $('admin-search-name').value = name;
          loadUsers(1, name);
        });
        item.append(link);
        return item;
      }));
    } catch (error) {
      onlineList.replaceChildren();
      onlineStatus.textContent = error.message;
    } finally { loadingOnlineUsers = false; }
  }

  function showOnlineUsers() {
    openPanel('online-users');
    onlineList.replaceChildren();
    onlineStatus.textContent = 'Loading online users…';
    loadOnlineUsers();
  }
  $('btn-admin-online-users').addEventListener('click', showOnlineUsers);
  setInterval(() => {
    loadGames();
    loadOnlineUsers();
  }, 3000);
  $('btn-admin-back').addEventListener('click', () => { replays.close(); back(); });
  $('btn-admin-clear-chat').addEventListener('click', async () => {
    if (!confirm('Clear the entire chat history?')) return;
    const button = $('btn-admin-clear-chat');
    button.disabled = true;
    try {
      await adminRequest('/api/chat/clear', { method: 'POST' });
      status('Chat history cleared.');
    } catch (error) { status(error.message); }
    finally { button.disabled = false; }
  });

  return (panel = 'gameplay', message = '') => {
    showAdmin();
    if (panel === 'store') openStore();
    else openPanel(panel);
    if (panel === 'games') loadGames();
    else if (panel === 'replays') replays.open();
    else if (panel === 'online-users') showOnlineUsers();
    else if (panel === 'npcs') loadNpcSettings();
    else if (panel === 'gameplay') loadGameSettings();
    else if (panel === 'xp') loadXp();
    if (message) status(message);
  };
}
