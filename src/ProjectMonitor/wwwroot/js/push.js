// Turns on Web Push for this browser: registers the service worker, subscribes with the server's VAPID key
// and stores the subscription. Works only in secure contexts (HTTPS or localhost).
(function () {
  const box = document.getElementById('push-controls');
  if (!box) return;
  const button = document.getElementById('push-enable');
  const state = document.getElementById('push-state');
  const token = document.querySelector('input[name="__RequestVerificationToken"]').value;
  const say = (text) => { state.textContent = text; };

  if (!window.isSecureContext) { say('Push needs HTTPS. Open the dashboard over https:// (or on localhost) to turn it on.'); return; }
  if (!('serviceWorker' in navigator) || !('PushManager' in window) || !('Notification' in window)) {
    say('This browser does not support push here. On iPhone or iPad, add the dashboard to the home screen and open it from there.');
    return;
  }

  const keyBytes = (b64) => {
    const pad = '='.repeat((4 - (b64.length % 4)) % 4);
    const raw = atob((b64 + pad).replace(/-/g, '+').replace(/_/g, '/'));
    return Uint8Array.from(raw, (c) => c.charCodeAt(0));
  };
  const device = () => {
    const ua = navigator.userAgent;
    const os = /Android/.test(ua) ? 'Android' : /iPhone|iPad/.test(ua) ? 'iOS' : /Mac/.test(ua) ? 'macOS' : /Windows/.test(ua) ? 'Windows' : /Linux/.test(ua) ? 'Linux' : 'Device';
    const browser = /Edg\//.test(ua) ? 'Edge' : /Firefox\//.test(ua) ? 'Firefox' : /Chrome\//.test(ua) ? 'Chrome' : /Safari\//.test(ua) ? 'Safari' : 'Browser';
    return `${browser} on ${os}`;
  };

  async function save(sub) {
    const json = sub.toJSON();
    const res = await fetch('/inbox?handler=Subscribe', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token },
      body: JSON.stringify({ endpoint: json.endpoint, keys: json.keys, device: device() }),
    });
    if (!res.ok) {
      const body = await res.json().catch(() => ({}));
      throw new Error(body.error || `server returned ${res.status}`);
    }
  }

  async function enable() {
    button.disabled = true;
    try {
      const permission = await Notification.requestPermission();
      if (permission !== 'granted') { say('Notifications are blocked for this site. Allow them in the browser settings, then try again.'); return; }
      const reg = await navigator.serviceWorker.register('/sw.js', { scope: '/' });
      await navigator.serviceWorker.ready;
      const sub = await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: keyBytes(box.dataset.vapid) });
      await save(sub);
      say('Push is on for this device.');
      location.reload();
    } catch (e) {
      say('Could not turn on push: ' + e.message);
    } finally {
      button.disabled = false;
    }
  }

  (async () => {
    const reg = await navigator.serviceWorker.getRegistration('/');
    const sub = reg && await reg.pushManager.getSubscription();
    if (sub && Notification.permission === 'granted') {
      await save(sub).catch(() => {});   // keeps the server copy current
      say('Push is on for this device.');
    } else {
      button.hidden = false;
      say(Notification.permission === 'denied' ? 'Notifications are blocked for this site in the browser settings.' : 'Push is off for this device.');
    }
  })();
  button.addEventListener('click', enable);
})();
