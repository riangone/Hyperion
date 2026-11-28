const CACHE_NAME = 'ai-chat-v8';
const STATIC_ASSETS = [
  '/translations.js',
];

const DEFAULT_ICON = '/icons/icon-192.png';
const DEFAULT_BADGE = '/icons/badge-72.png';

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE_NAME).then((cache) => cache.addAll(STATIC_ASSETS))
  );
  self.skipWaiting();
});

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys().then((keys) =>
      Promise.all(keys.filter((k) => k !== CACHE_NAME).map((k) => caches.delete(k)))
    )
  );
  self.clients.claim();
});

self.addEventListener('fetch', (event) => {
  const url = new URL(event.request.url);

  // POST とAPI（長時間のSSEストリームを含む）、および Push/PWA 制御ファイルは
  // Service Worker でキャッシュ・横取りせずネットワークに直接任せる。
  if (
    event.request.method !== 'GET' ||
    url.pathname.startsWith('/api/') ||
    url.pathname === '/sw.js' ||
    url.pathname === '/manifest.json' ||
    url.pathname === '/push-notifications.js'
  ) {
    return;
  }

  // HTML pages: always network, never cache
  if (
    url.pathname.startsWith('/components/') ||
    url.pathname.endsWith('.html') ||
    url.pathname === '/'
  ) {
    event.respondWith(fetch(event.request));
    return;
  }

  // JS/CSS/icons: network first, fall back to cache
  event.respondWith(
    fetch(event.request)
      .then((response) => {
        if (response.ok) {
          const clone = response.clone();
          caches.open(CACHE_NAME).then((cache) => cache.put(event.request, clone));
        }
        return response;
      })
      .catch(() => caches.match(event.request))
  );
});

self.addEventListener('push', (event) => {
  if (!event.data) {
    return;
  }

  let title = 'AI Chat';
  let options = {
    body: '',
    icon: DEFAULT_ICON,
    badge: DEFAULT_BADGE,
    tag: 'aichat-notification',
    renotify: true,
    vibrate: [100, 50, 100],
    data: { url: '/' }
  };

  try {
    const data = event.data.json();
    title = data.title || 'AI Chat Notification';
    options = {
      body: data.body || '',
      icon: data.icon || DEFAULT_ICON,
      badge: data.badge || DEFAULT_BADGE,
      tag: data.tag || 'aichat-notification',
      renotify: true,
      vibrate: [100, 50, 100],
      data: {
        url: data.url || '/'
      }
    };
  } catch (err) {
    console.warn('[Service Worker] Non-JSON push payload, falling back to text:', err);
    options.body = event.data.text();
  }

  event.waitUntil(self.registration.showNotification(title, options));
});

self.addEventListener('notificationclick', (event) => {
  event.notification.close();
  const rawUrl = (event.notification.data && event.notification.data.url) || '/';
  const targetUrl = new URL(rawUrl, self.location.origin).href;

  event.waitUntil(
    clients.matchAll({ type: 'window', includeUncontrolled: true }).then(async (windowClients) => {
      for (const client of windowClients) {
        if (client.url === targetUrl && 'focus' in client) {
          return client.focus();
        }
      }
      if (windowClients.length > 0) {
        const client = windowClients[0];
        if ('navigate' in client && client.url !== targetUrl) {
          try {
            await client.navigate(targetUrl);
          } catch (err) {
            console.warn('[Service Worker] client.navigate failed:', err);
          }
        }
        if ('focus' in client) {
          return client.focus();
        }
      }
      if (clients.openWindow) {
        return clients.openWindow(targetUrl);
      }
    })
  );
});

self.addEventListener('pushsubscriptionchange', (event) => {
  event.waitUntil((async () => {
    try {
      let subscription = event.newSubscription;
      if (!subscription) {
        let applicationServerKey =
          event.oldSubscription &&
          event.oldSubscription.options &&
          event.oldSubscription.options.applicationServerKey;

        if (!applicationServerKey) {
          const res = await fetch('/api/notifications/vapid-public-key', {
            credentials: 'include'
          });
          if (res.ok) {
            const data = await res.json();
            if (data.publicKey) {
              applicationServerKey = urlBase64ToUint8Array(data.publicKey);
            }
          }
        }

        if (applicationServerKey) {
          subscription = await self.registration.pushManager.subscribe({
            userVisibleOnly: true,
            applicationServerKey
          });
        }
      }

      if (subscription) {
        const subJson = subscription.toJSON();
        if (subJson && subJson.endpoint && subJson.keys && subJson.keys.p256dh && subJson.keys.auth) {
          await fetch('/api/notifications/subscribe', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            credentials: 'include',
            body: JSON.stringify({
              endpoint: subJson.endpoint,
              p256dh: subJson.keys.p256dh,
              auth: subJson.keys.auth
            })
          });
        }
      }
    } catch (err) {
      console.error('[Service Worker] pushsubscriptionchange failed:', err);
    }
  })());
});

function urlBase64ToUint8Array(base64String) {
  const padding = '='.repeat((4 - (base64String.length % 4)) % 4);
  const base64 = (base64String + padding).replace(/-/g, '+').replace(/_/g, '/');
  const rawData = atob(base64);
  const outputArray = new Uint8Array(rawData.length);
  for (let i = 0; i < rawData.length; ++i) {
    outputArray[i] = rawData.charCodeAt(i);
  }
  return outputArray;
}
