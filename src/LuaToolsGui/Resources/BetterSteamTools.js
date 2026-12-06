(() => {
  'use strict';
  const version = '1.1.7';
  if (window.__BetterSteamTools?.version === version) return;
  window.__BetterSteamTools?.dispose();
  const text = __BST_TEXT__;
  const legacy = '.luatools-header-button';
  const style = document.createElement('style');
  style.textContent = `${legacy},#lt-settings-check{display:none!important}
    #bettersteamtools-add{display:inline-flex;align-items:center;gap:8px;flex-wrap:wrap;margin:0 6px;vertical-align:middle;max-width:100%}
    #bettersteamtools-add > a{cursor:pointer}
    #bettersteamtools-add > a:focus-visible{outline:2px solid #67c1f5;outline-offset:2px}
    #bettersteamtools-add > a[aria-disabled="true"]{opacity:.65;cursor:wait}
    #bettersteamtools-add [data-status]{position:absolute;width:1px;height:1px;margin:-1px;padding:0;border:0;overflow:hidden;clip-path:inset(50%);white-space:nowrap}`;
  (document.head || document.documentElement).appendChild(style);
  let element, currentId, pollTimer, syncing = false, disposed = false;
  const rpc = async (method, appid) => {
    const result = await window.Millennium.callServerMethod('luatools', method, {appid});
    const data = typeof result === 'string' ? JSON.parse(result) : result;
    if (!data || data.success !== true) throw new Error(text.error);
    return data;
  };
  function selection() {
    const match = location.pathname.match(/\/app\/(\d+)(?:\/|$)/);
    if (location.hostname === 'store.steampowered.com' && match) {
      return {id: Number(match[1]), host: document.querySelector('.apphub_OtherSiteInfo,.game_area_purchase,.apphub_AppName')};
    }
    // Library detail views can expose the selected game's store link. Never infer an AppID
    // from library sidebars or an arbitrary list of games.
    if (location.hostname === 'steamloopback.host' || (location.protocol === 'about:' && window.SteamClient)) {
      const detail = document.querySelector('[data-testid="app-details"],[class*="appdetails_Glassy"],[class*="appdetails_Container"]');
      const link = detail?.querySelector('a[href*="store.steampowered.com/app/"]');
      const id = link?.href.match(/store\.steampowered\.com\/app\/(\d+)(?:\/|$)/)?.[1];
      if (id) return {id: Number(id), host: detail};
    }
    return null;
  }
  function sync() {
    if (disposed || syncing) return;
    syncing = true;
    try {
      const selected = selection();
      if (!selected?.host || !Number.isSafeInteger(selected.id) || selected.id <= 0 || selected.id >= 2000000000) {
        element?.remove(); element = null; currentId = null; clearTimeout(pollTimer); return;
      }
      // Keep a real original action even when the original frontend hides it for an installed Lua.
      // Its existing delegated click handler still runs the normal sources/FastFetch/auth pipeline.
      if (!selected.host.querySelector('.luatools-button')) {
        const original = document.createElement('a'); original.href = '#';
        original.className = 'btnv6_blue_hoverfade btn_medium luatools-button';
        original.dataset.bstOriginal = String(selected.id);
        const label = document.createElement('span'); label.textContent = 'Add via LuaTools';
        original.appendChild(label); original.title = 'Add via LuaTools';
        original.addEventListener('click', event => event.preventDefault());
        selected.host.appendChild(original);
      }
      if (element?.isConnected && currentId === selected.id) return;
      element?.remove(); clearTimeout(pollTimer);
      const id = currentId = selected.id;
      const box = element = document.createElement('div'); box.id = 'bettersteamtools-add';
      const add = document.createElement('a'); add.href = '#';
      add.className = 'btnv6_blue_hoverfade btn_medium';
      const title = document.createElement('span'); title.textContent = text.add;
      add.appendChild(title); add.setAttribute('aria-label', text.add);
      add.title = text.add + ' · ' + text.provider;
      const open = document.createElement('a'); open.href = '#';
      open.className = 'btnv6_blue_hoverfade btn_medium'; open.dataset.openluapack = '';
      const openTitle = document.createElement('span'); openTitle.textContent = text.open;
      open.appendChild(openTitle); open.setAttribute('aria-label', text.open);
      const status = document.createElement('div'); status.dataset.status = ''; status.setAttribute('role', 'status'); status.setAttribute('aria-live', 'polite');
      box.append(add, open, status); selected.host.appendChild(box);
      const show = data => {
        if (!box.isConnected || currentId !== id) return;
        add.setAttribute('aria-disabled', String(Boolean(data.busy)));
        open.setAttribute('aria-disabled', String(Boolean(data.busy)));
        status.textContent = data.error || data.message || '';
        add.title = [text.add, text.provider, status.textContent].filter(Boolean).join(' · ');
        add.setAttribute('data-tooltip-text', add.title);
        open.title = [text.open, status.textContent].filter(Boolean).join(' · ');
        open.setAttribute('data-tooltip-text', open.title);
      };
      const poll = async () => {
        try {
          const data = await rpc('GetWalftechAddStatus', id); show(data);
          if (data.busy && box.isConnected && currentId === id) pollTimer = setTimeout(poll, 900);
        } catch { show({error: text.error}); }
      };
      add.addEventListener('click', async event => {
        event.preventDefault(); event.stopPropagation();
        if (add.getAttribute('aria-disabled') === 'true') return;
        show({busy: true, message: text.loading});
        try { await rpc('StartWalftechAdd', id); await poll(); }
        catch { show({error: text.error}); }
      });
      open.addEventListener('click', async event => {
        event.preventDefault(); event.stopPropagation();
        if (open.getAttribute('aria-disabled') === 'true') return;
        show({busy: true, message: text.loading});
        try { await rpc('StartOpenLuaPackAdd', id); await poll(); }
        catch { show({error: text.error}); }
      });
      // Resume status after SPA navigation without starting another download.
      void poll();
    } finally { syncing = false; }
  }
  let scheduled = false;
  const observer = new MutationObserver(() => {
    if (!scheduled) { scheduled = true; queueMicrotask(() => { scheduled = false; sync(); }); }
  });
  observer.observe(document.documentElement, {childList: true, subtree: true});
  const interval = setInterval(sync, 1500);
  window.__BetterSteamTools = {version, dispose() {
    disposed = true; observer.disconnect(); clearInterval(interval); clearTimeout(pollTimer); element?.remove(); style.remove();
    document.querySelectorAll('[data-bst-original]').forEach(action => action.remove());
  }};
  sync();
})();
