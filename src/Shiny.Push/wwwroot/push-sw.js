// Shiny Push Service Worker
// This file can be used as a standalone service worker, or its handlers can be
// imported into your own service worker via:
//   importScripts('./_content/Shiny.Push/push-sw.js');

self.addEventListener('push', event => {
    let payload = {};
    try {
        payload = event.data ? event.data.json() : {};
    } catch (e) {
        payload = { body: event.data ? event.data.text() : '' };
    }

    const title = payload.title || (payload.notification && payload.notification.title) || 'Notification';
    const body = payload.body || (payload.notification && payload.notification.body) || '';
    const icon = payload.icon || (payload.notification && payload.notification.icon);
    // a large image shown in the notification body (Chromium; other browsers ignore it)
    const image = payload.image || (payload.notification && payload.notification.image) || null;
    const data = payload.data || {};

    event.waitUntil((async () => {
        await self.registration.showNotification(title, {
            body: body,
            icon: icon,
            image: image || undefined,
            data: { title: title, body: body, image: image, data: data }
        });
        await broadcastToClients({
            shinyPush: true,
            type: 'push-received',
            title: title,
            body: body,
            image: image,
            data: data
        });
    })());
});

self.addEventListener('notificationclick', event => {
    event.notification.close();
    const stored = event.notification.data || {};
    const message = {
        shinyPush: true,
        type: 'notification-click',
        clickId: shinyPushNewClickId(),
        clickedAt: Date.now(),
        title: stored.title || null,
        body: stored.body || null,
        image: stored.image || null,
        data: stored.data || {}
    };

    event.waitUntil((async () => {
        // kept for a page that isn't listening yet (no tab open, or one still starting) - the page raises the click
        // once, whether it gets this or the message below
        await shinyPushPutState(SHINY_PUSH_PENDING_CLICK_URL, message);

        const options = await shinyPushGetState(SHINY_PUSH_OPTIONS_URL);
        const appUrl = (options && options.appUrl) || self.registration.scope;

        const allClients = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
        const client = allClients.find(x => x.url.startsWith(appUrl) && 'focus' in x)
            || allClients.find(x => 'focus' in x);

        if (client) {
            await client.focus();
            client.postMessage(message);
        } else if (self.clients.openWindow) {
            // the app's own URL (its <base href>), not the origin root - an app under a sub-path opened the wrong page
            await self.clients.openWindow(appUrl);
        }
    })());
});

self.addEventListener('pushsubscriptionchange', event => {
    event.waitUntil((async () => {
        let subscription = event.newSubscription || null;
        if (!subscription) {
            // Chrome usually passes no old subscription - resubscribe with the VAPID key the page saved
            let options = event.oldSubscription ? event.oldSubscription.options : null;
            if (!options) {
                const saved = await shinyPushGetState(SHINY_PUSH_OPTIONS_URL);
                if (!saved || !saved.vapidPublicKey) return;
                options = { userVisibleOnly: true, applicationServerKey: shinyPushUrlB64ToUint8Array(saved.vapidPublicKey) };
            }
            subscription = await self.registration.pushManager.subscribe(options);
        }

        // a page that isn't open now compares the subscription with its stored one at its next start
        await broadcastToClients({
            shinyPush: true,
            type: 'subscription-change',
            subscription: JSON.stringify(subscription),
            endpoint: subscription.endpoint
        });
    })());
});

async function broadcastToClients(message) {
    const allClients = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
    for (const client of allClients) {
        client.postMessage(message);
    }
}

// state shared with push.js through Cache Storage
const SHINY_PUSH_STATE_CACHE = 'shiny-push';
const SHINY_PUSH_PENDING_CLICK_URL = '/__shiny-push/pending-click';
const SHINY_PUSH_OPTIONS_URL = '/__shiny-push/options';

function shinyPushStateUrl(path) {
    return new URL(path, self.location.origin).href;
}

async function shinyPushPutState(path, value) {
    try {
        const cache = await caches.open(SHINY_PUSH_STATE_CACHE);
        await cache.put(shinyPushStateUrl(path), new Response(JSON.stringify(value), { headers: { 'Content-Type': 'application/json' } }));
    } catch (e) {
        console.warn('[Shiny.Push] could not save push state', e);
    }
}

async function shinyPushGetState(path) {
    try {
        const cache = await caches.open(SHINY_PUSH_STATE_CACHE);
        const response = await cache.match(shinyPushStateUrl(path));
        return response ? await response.json() : null;
    } catch (e) {
        return null;
    }
}

function shinyPushNewClickId() {
    return (self.crypto && self.crypto.randomUUID) ? self.crypto.randomUUID() : (Date.now() + '-' + Math.random());
}

function shinyPushUrlB64ToUint8Array(base64String) {
    const padding = '='.repeat((4 - base64String.length % 4) % 4);
    const base64 = (base64String + padding).replace(/-/g, '+').replace(/_/g, '/');
    const rawData = atob(base64);
    const outputArray = new Uint8Array(rawData.length);
    for (let i = 0; i < rawData.length; ++i) {
        outputArray[i] = rawData.charCodeAt(i);
    }
    return outputArray;
}
