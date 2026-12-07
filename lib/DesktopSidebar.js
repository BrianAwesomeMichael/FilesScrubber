(() => {
  if (location.origin !== 'https://dumpe.report' || location.pathname !== '/latest.html') return;
  const token = new URLSearchParams(location.search).get('t');
  if (!token) return;

  let lastInput = -1000;
  for (const type of ['keydown', 'pointermove', 'pointerdown', 'wheel']) {
    addEventListener(type, event => {
      const now = performance.now();
      if (!event.isTrusted || now - lastInput < 500) return;
      lastInput = now;
      chrome.webview.postMessage('desktop-input');
    }, { capture: true, passive: true });
  }

  async function request(action) {
    const response = await fetch('/api/' + action, { method: 'POST', headers: { 'X-Token': token } });
    if (!response.ok) throw new Error("Couldn't reach Dumpé.");
    const result = await response.json();
    if (!result.ok) throw new Error(result.error);
    return result;
  }

  addEventListener('DOMContentLoaded', async () => {
    const foot = document.querySelector('.side .foot');
    if (!foot) return;
    const panel = document.createElement('div');
    panel.style.marginTop = '10px';
    const line = text => {
      const item = document.createElement('div');
      item.textContent = text;
      panel.append(item);
      return item;
    };
    const button = (text, action) => {
      const item = document.createElement('button');
      item.type = 'button';
      item.className = 'nav';
      item.style.cssText = 'display:block;white-space:normal;padding:4px 0;font:inherit';
      item.textContent = text;
      item.onclick = async () => {
        item.disabled = true;
        message.textContent = '';
        try {
          const result = await request(action);
          message.textContent = result.message || '';
          await refresh();
        } catch (error) {
          message.textContent = error.message;
        } finally {
          item.disabled = false;
        }
      };
      panel.append(item);
      return item;
    };
    const next = line('');
    const setup = button('Nightly scan is off. Set it up', 'setupnightly');
    const notifications = button('Set up notifications', 'setupnotifications');
    const version = button('', 'checkupdate');
    version.title = 'Check for updates';
    const status = line('');
    const updated = line('');
    button('Action log', 'actionlog');
    const message = line('');
    message.setAttribute('role', 'status');

    async function refresh() {
      const info = await request('appinfo');
      next.textContent = info.nextDig ? 'Next dig: ' + info.nextDig : '';
      setup.style.display = info.nextDig ? 'none' : 'block';
      notifications.style.display = info.nextDig && !info.notificationsReady ? 'block' : 'none';
      version.textContent = 'Version ' + info.version;
      status.textContent = info.updateStatus;
      updated.textContent = info.updatedVersion ? 'Updated to ' + info.updatedVersion : '';
    }

    try {
      await refresh();
      foot.append(panel);
      setInterval(() => refresh().catch(() => {}), 8000);
    } catch {}
  });
})();
