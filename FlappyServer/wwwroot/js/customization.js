import { apiFetch } from './client-build.js';
import { bindHelpPopover } from './help-popover.js';
import { drawBirdSprite } from './birds.js';
import { WorldRenderer } from './world3d.js';

export function createCustomization({ getAccount, isOpen, loadSkins, onEquip }) {
  const $ = id => document.getElementById(id);
  const list = $('customization-items');
  const status = $('customization-status');
  const tabs = [...$('customization-tabs').querySelectorAll('button')];
  const canvas = $('customization-preview');
  const reset = $('btn-preview-reset');
  // Each slot overrides the equipped look independently while trying items on.
  const previews = new Map();
  let renderer, previewOwner, busy = false;
  let category = 'skins';
  const storeButton = $('btn-coin-store');
  const store = $('coin-store');
  let catalogRequest = 0, appliedCatalog = 0;

  function setStoreEnabled(enabled) {
    storeButton.disabled = !enabled;
    storeButton.title = enabled ? '' : 'Coin Store is unavailable';
    for (const button of list.querySelectorAll('[data-get-coins]')) button.disabled = !enabled || busy;
    if (!enabled && store.open) store.close();
  }

  async function loadCatalog() {
    const request = ++catalogRequest;
    const response = await apiFetch('/api/customization', { cache: 'no-store' });
    if (!response.ok) throw new Error();
    const catalog = await response.json();
    if (request > appliedCatalog) {
      appliedCatalog = request;
      setStoreEnabled(catalog.coinStoreEnabled === true);
    }
    return catalog;
  }

  const usd = new Intl.NumberFormat(undefined, { style: 'currency', currency: 'USD' });
  let storeVisit = 0;
  async function openCoinStore(item, balance) {
    if (storeButton.disabled || !isOpen()) return;
    const visit = ++storeVisit;
    status.textContent = '';
    try {
      const catalog = await loadCatalog();
      if (visit !== storeVisit || !isOpen()) return;
      if (storeButton.disabled || !catalog.coinStoreEnabled) {
        status.textContent = 'Coin Store is unavailable.';
        return;
      }
      const shortfall = $('coin-store-shortfall');
      shortfall.hidden = !item;
      shortfall.textContent = item ? `You need ${Math.max(0, item.price - balance).toLocaleString()} more coins for ${item.name}.` : '';
      const packs = $('coin-store-packs');
      packs.replaceChildren();
      for (const pack of catalog.coinPacks) {
        const row = document.createElement('li');
        const name = document.createElement('span'), amount = document.createElement('strong'), price = document.createElement('b');
        name.textContent = pack.name;
        amount.className = 'coin-amount';
        amount.textContent = `${pack.coins.toLocaleString()} coins`;
        price.textContent = usd.format(pack.priceUsd);
        if (pack.salePriceUsd != null) {
          const original = document.createElement('s');
          original.textContent = usd.format(pack.priceUsd);
          const sale = document.createElement('span');
          sale.textContent = 'Sale ' + usd.format(pack.salePriceUsd);
          price.replaceChildren(original, sale);
        }
        row.append(name, amount, price);
        packs.append(row);
      }
      store.showModal();
    } catch {
      if (isOpen() && visit === storeVisit) status.textContent = 'Could not load coin packs. Try opening the store again.';
    }
  }
  $('btn-coin-store').addEventListener('click', () => openCoinStore());

  const guide = $('coin-guide');
  bindHelpPopover($('coin-help'), guide, async () => {
    const description = guide.querySelector('p'), limits = guide.querySelector('ul');
    try {
      const catalog = await loadCatalog();
      const bonus = catalog.rewards.find(f => f.key === 'levelCoins').value;
      description.textContent = `Sign in and pass pipe ${catalog.pipesBeforeCoins + 1} to start earning. Before multipliers, the first paying pipe is worth 3 coins in solo or 4 in multiplayer. Each additional pipe earns 1, plus ${catalog.milestoneCoins} every ${catalog.milestonePipes} paying pipes across runs. Multiplayer pipe rewards require at least two racers. Coins are credited at the end of the run.`
        + (bonus ? ` Each level gained adds ${bonus.toLocaleString()} base bonus coins. The mode multiplier applies to this bonus separately from the pipe cap.` : '');
      limits.replaceChildren(...catalog.rewards.filter(f => f.key.endsWith('Cap')).map(f => {
        const row = document.createElement('li');
        const rate = catalog.rewards.find(field => field.key === f.key.slice(0, -3) + 'Coins').value;
        row.textContent = `${f.group} · ${rate.toLocaleString()}× · up to ${f.value.toLocaleString()} pipe coins`;
        return row;
      }));
    } catch {
      description.textContent = 'Could not load coin rewards. Reopen to retry.';
      limits.replaceChildren();
    }
  });

  function drawPreview(now) {
    const account = getAccount();
    const wallet = account?.wallet;
    let equipped = wallet?.equipped ?? 0;
    for (const { item, slotMask } of previews.values()) {
      if (slotMask) equipped = (equipped & ~slotMask) | item.accessory;
    }
    const skin = previews.get('skin')?.item.id ?? account?.skin ?? 'default';
    const theme = previews.get('theme')?.item.id ?? wallet?.theme ?? 'classic';
    renderer ??= new WorldRenderer(canvas);
    renderer.drawPreview(skin, account?.admin ?? false, (account?.accessories ?? 0) | equipped, theme, now);
  }

  function updatePreviewLabel() {
    const picks = $('preview-picks');
    for (const chip of [...picks.children]) {
      if (previews.get(chip.dataset.slot)?.item.id !== chip.dataset.item) chip.remove();
    }
    for (const [slot, { item }] of previews) {
      if ([...picks.children].some(chip => chip.dataset.slot === slot)) continue;
      const chip = document.createElement('li');
      chip.dataset.slot = slot;
      chip.dataset.item = item.id;
      const remove = document.createElement('button');
      remove.type = 'button';
      remove.textContent = item.name + ' ×';
      remove.setAttribute('aria-label', `Remove ${item.name} from preview`);
      remove.addEventListener('click', () => {
        previews.delete(slot);
        updatePreviewLabel();
        const next = picks.querySelector('button') ?? tabs.find(tab => tab.dataset.category === category);
        next.focus({ preventScroll: true });
      });
      chip.append(remove);
      picks.append(chip);
    }
    $('equipped-look').hidden = previews.size > 0;
    reset.hidden = !previews.size;
    for (const button of list.querySelectorAll('[data-preview-slot]')) {
      const active = previews.get(button.dataset.previewSlot)?.item.id === button.dataset.item;
      button.setAttribute('aria-pressed', String(active));
      button.textContent = active ? 'Previewing' : 'Preview';
    }
  }

  async function render() {
    if (!isOpen()) return;
    const account = getAccount();
    if (previewOwner !== account?.name) {
      previews.clear();
      previewOwner = account?.name;
    }
    const balance = $('coin-balance');
    balance.hidden = !account?.wallet;
    balance.textContent = account?.wallet ? `${account.wallet.coins.toLocaleString()} coins` : '';
    $('btn-customization-login').hidden = !!account;
    updatePreviewLabel();

    const section = category;
    let items;
    try {
      items = section === 'skins' ? await loadSkins() : (await loadCatalog()).items;
    } catch {
      if (isOpen() && category === section) status.textContent = 'Could not load the catalog. Reopen this section to retry.';
      return;
    }
    if (!isOpen() || category !== section || account !== getAccount()) return;
    list.replaceChildren();
    const allowed = items.filter(item => section === 'skins'
      ? !item.requiresAccessory || (account?.accessories & item.requiresAccessory)
      : item.category === section);
    for (const item of allowed) {
      const slotMask = item.accessory ? allowed.reduce((mask, option) => mask | option.accessory, 0) : 0;
      list.append(makeCard(item, section, account, slotMask));
    }
    updatePreviewLabel();
  }

  function makeCard(item, section, account, slotMask) {
    const isSkin = section === 'skins';
    const wallet = account?.wallet;
    const assignedSkin = isSkin && account?.skin === item.id && account.level < item.unlockLevel;
    const owned = isSkin ? assignedSkin || (account?.level ?? -1) >= item.unlockLevel
      : !item.isStoreItem || wallet?.owned.includes(item.id);
    const equipped = isSkin ? account?.skin === item.id
      : item.slot === 'theme' ? (wallet?.theme ?? 'classic') === item.id : !!(wallet?.equipped & item.accessory);
    const card = document.createElement('article');
    card.id = 'cosmetic-' + item.id;
    card.className = 'skin-card' + (equipped ? ' equipped' : '') + (owned ? '' : ' locked');
    if (isSkin) {
      const thumb = document.createElement('canvas');
      thumb.width = thumb.height = 144;
      thumb.setAttribute('aria-hidden', 'true');
      const ctx = thumb.getContext('2d');
      ctx.setTransform(3, 0, 0, 3, 66, 75);
      ctx.rotate(-0.12);
      drawBirdSprite(ctx, item.id, account?.admin, (account?.accessories ?? 0) | (wallet?.equipped ?? 0));
      card.append(thumb);
    }
    const name = document.createElement('h3');
    name.className = 'skin-name';
    name.textContent = item.name;
    const state = document.createElement('p');
    state.className = 'skin-state';
    state.textContent = isSkin ? item.requiresAccessory ? 'Special'
        : assignedSkin ? 'Admin equipped' : owned ? 'Unlocked' : item.unlockLevel ? `Level ${item.unlockLevel}` : 'Starter skin'
      : owned ? ({ hand: 'Hand-held', head: 'Headwear', face: 'Eyewear', trail: 'Trail', theme: 'Theme' }[item.slot] ?? 'Owned')
      : `${item.price.toLocaleString()} coins`;
    if (!isSkin && !owned) state.classList.add('coin-amount');

    const actions = document.createElement('div');
    actions.className = 'cosmetic-actions';
    const previewButton = document.createElement('button');
    previewButton.type = 'button';
    previewButton.className = 'glossy alt menu-button';
    previewButton.textContent = 'Preview';
    const slot = isSkin ? 'skin' : item.slot;
    previewButton.dataset.previewSlot = slot;
    previewButton.dataset.item = item.id;
    previewButton.setAttribute('aria-label', `Preview ${item.name}`);
    previewButton.addEventListener('click', () => {
      if (previews.get(slot)?.item.id === item.id) previews.delete(slot);
      else previews.set(slot, { item, slotMask });
      updatePreviewLabel();
    });
    actions.append(previewButton);

    const removable = equipped && !!item.accessory;
    const action = removable ? 'remove' : isSkin || owned ? 'equip' : 'buy';
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'glossy menu-button';
    button.textContent = equipped ? 'Equipped' : action === 'buy' ? 'Buy' : 'Equip';
    if (removable) {
      button.classList.add('removable');
      button.title = 'Remove ' + item.name;
    }
    button.setAttribute('aria-label', removable ? `Remove equipped ${item.name}` : `${button.textContent} ${item.name}`);
    button.disabled = busy || !account || (equipped && !removable) || (isSkin && !owned) || (!isSkin && !wallet);
    const getCoins = action === 'buy' && wallet?.coins < item.price;
    if (getCoins) {
      button.dataset.getCoins = '';
      button.disabled ||= storeButton.disabled;
      button.textContent = 'Get coins';
      button.setAttribute('aria-label', 'Open Coin Store for ' + item.name);
      button.setAttribute('aria-haspopup', 'dialog');
    }
    button.addEventListener('click', () => {
      const balance = getAccount()?.wallet?.coins;
      if (getCoins || (action === 'buy' && balance < item.price)) openCoinStore(balance < item.price ? item : null, balance);
      else change(item, section, action, card);
    });
    actions.append(button);
    card.append(name, state, actions);
    return card;
  }

  async function change(item, section, action, card) {
    if (busy) return;
    const name = getAccount()?.name;
    const isSkin = section === 'skins';
    const slot = isSkin ? 'skin' : item.slot;
    const originalPreview = previews.get(slot);
    busy = true;
    for (const button of list.querySelectorAll('.cosmetic-actions button:not(.alt)')) button.disabled = true;
    status.textContent = '';
    try {
      const response = await apiFetch(isSkin ? '/api/auth/skin' : '/api/auth/customization', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(isSkin ? { skin: item.id } : { item: item.id, action, expectedPrice: item.price }),
      });
      const data = await response.json().catch(() => ({}));
      if (data.code === 'insufficient_coins' && getAccount()?.name === name && Number.isFinite(data.balance)) {
        getAccount().wallet.coins = data.balance;
        if (!storeButton.disabled && isOpen() && category === section && data.balance < item.price) {
          openCoinStore(item, data.balance);
          return;
        }
      }
      if (!response.ok) throw new Error(data.error || 'Could not save that change.');
      const account = getAccount();
      if (account?.name !== name) return;
      if (isSkin) account.skin = data.skin;
      else account.wallet = data;
      if (action !== 'buy') onEquip();
      if (action !== 'buy' && previews.get(slot) === originalPreview) previews.delete(slot);
      status.textContent = `${item.name} ${{ buy: 'purchased', equip: 'equipped', remove: 'removed' }[action]}.`;
    } catch (error) {
      status.textContent = error.message;
    } finally {
      busy = false;
      const restoreFocus = card.contains(document.activeElement) || document.activeElement === document.body;
      await render();
      if (isOpen() && category === section && restoreFocus)
        ($(card.id)?.querySelector('.cosmetic-actions button:not(.alt):enabled')
          ?? $(card.id)?.querySelector('.cosmetic-actions .alt'))?.focus();
    }
  }

  for (const tab of tabs) {
    tab.addEventListener('click', () => {
      category = tab.dataset.category;
      for (const button of tabs) {
        button.setAttribute('aria-pressed', String(button === tab));
        button.classList.toggle('alt', button !== tab);
      }
      status.textContent = '';
      list.scrollTop = 0;
      list.replaceChildren();
      render();
    });
  }
  reset.addEventListener('click', () => {
    previews.clear();
    updatePreviewLabel();
    tabs.find(tab => tab.dataset.category === category)?.focus({ preventScroll: true });
  });

  return {
    open() {
      const visit = ++storeVisit;
      appliedCatalog = catalogRequest;
      setStoreEnabled(false);
      loadCatalog().catch(() => {
        if (isOpen() && visit === storeVisit && storeButton.disabled) status.textContent = 'Could not load Coin Store availability.';
      });
      previews.clear();
      tabs[0].click();
    },
    render,
    drawPreview,
  };
}
