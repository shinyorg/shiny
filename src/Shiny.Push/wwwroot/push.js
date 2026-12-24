let dotNetRef;
let serviceWorkerReg;
let messageListenerAttached = false;
const handledClicks = new Set();

// shared with push-sw.js through Cache Storage (both contexts can read it, and it survives the worker being stopped)
const STATE_CACHE = 'shiny-push';
const PENDING_CLICK_URL = '/__shiny-push/pending-click';
const OPTIONS_URL = '/__shiny-push/options';
// a click is only delivered to a page that opens within this long
const PENDING_CLICK_MAX_AGE_MS = 5 * 60 * 1000;

function isSupported() {
    return ('Notification' in window)
        && ('serviceWorker' in navigator)
        && ('PushManager' in window);
}

export function getPermission() {
    if (!isSupported()) return 'unsupported';
    return Notification.permission;
}

export async function subscribe(vapidPublicKey, swPath, ref) {
    if (!isSupported()) return null;

    dotNetRef = ref;
    attachListener();

    const permission = await Notification.requestPermission();
    if (permission !== 'granted') {
        return { permission: permission, subscription: null, endpoint: null };
    }

    serviceWorkerReg = await navigator.serviceWorker.register(swPath);
    await navigator.serviceWorker.ready;
    await saveOptions(vapidPublicKey);

    let subscription = await serviceWorkerReg.pushManager.getSubscription();
    if (!subscription) {
        subscription = await serviceWorkerReg.pushManager.subscribe({
            userVisibleOnly: true,
            applicationServerKey: urlB64ToUint8Array(vapidPublicKey)
        });
    }

    await deliverPendingClick();

    return {
        permission: 'granted',
        subscription: JSON.stringify(subscription),
        endpoint: subscription.endpoint
    };
}

// called at startup for a device that is already subscribed: listens for the service worker from the first moment
// (not only once RequestAccess runs again), hands over a click that opened this page, and returns the current
// subscription so a renewal made while no page was open reaches the app
export async function attach(vapidPublicKey, swPath, ref) {
    if (!isSupported()) return null;

    dotNetRef = ref;
    attachListener();

    if (Notification.permission !== 'granted') {
        return { permission: Notification.permission, subscription: null, endpoint: null };
    }

    serviceWorkerReg = await navigator.serviceWorker.register(swPath);
    await saveOptions(vapidPublicKey);
    const subscription = await serviceWorkerReg.pushManager.getSubscription();

    await deliverPendingClick();

    return {
        permission: 'granted',
        subscription: subscription ? JSON.stringify(subscription) : null,
        endpoint: subscription ? subscription.endpoint : null
    };
}

export async function unsubscribe() {
    if (!serviceWorkerReg) {
        if (!isSupported()) return;
        serviceWorkerReg = await navigator.serviceWorker.getRegistration();
        if (!serviceWorkerReg) return;
    }

    const subscription = await serviceWorkerReg.pushManager.getSubscription();
    if (subscription) {
        await subscription.unsubscribe();
    }

    if (messageListenerAttached) {
        navigator.serviceWorker.removeEventListener('message', handleServiceWorkerMessage);
        messageListenerAttached = false;
    }
}

function attachListener() {
    if (!messageListenerAttached) {
        navigator.serviceWorker.addEventListener('message', handleServiceWorkerMessage);
        messageListenerAttached = true;
    }
}

function handleServiceWorkerMessage(event) {
    if (!dotNetRef || !event.data || !event.data.shinyPush) return;

    const msg = event.data;
    switch (msg.type) {
        case 'push-received':
            dotNetRef.invokeMethodAsync('OnPushReceived', msg.data || {}, msg.title || null, msg.body || null, msg.image || null);
            break;
        case 'notification-click':
            deliverClick(msg);
            break;
        case 'subscription-change':
            dotNetRef.invokeMethodAsync('OnSubscriptionChanged', msg.subscription, msg.endpoint);
            break;
    }
}

// a click reaches the page as a message, as the pending click in the cache, or both - it is raised once
function deliverClick(msg) {
    if (msg.clickId) {
        if (handledClicks.has(msg.clickId)) return;
        handledClicks.add(msg.clickId);
        clearPendingClick(msg.clickId);
    }
    dotNetRef.invokeMethodAsync('OnNotificationClicked', msg.data || {}, msg.title || null, msg.body || null, msg.image || null);
}

async function deliverPendingClick() {
    if (!dotNetRef || !('caches' in window)) return;
    try {
        const cache = await caches.open(STATE_CACHE);
        const response = await cache.match(stateUrl(PENDING_CLICK_URL));
        if (!response) return;

        const msg = await response.json();
        if (!msg || !msg.clickId || Date.now() - (msg.clickedAt || 0) > PENDING_CLICK_MAX_AGE_MS) {
            await cache.delete(stateUrl(PENDING_CLICK_URL));
            return;
        }
        deliverClick(msg);
    } catch (e) {
        console.warn('[Shiny.Push] could not read the pending notification click', e);
    }
}

async function clearPendingClick(clickId) {
    if (!('caches' in window)) return;
    try {
        const cache = await caches.open(STATE_CACHE);
        const response = await cache.match(stateUrl(PENDING_CLICK_URL));
        if (!response) return;

        const msg = await response.json();
        if (msg && msg.clickId === clickId) {
            await cache.delete(stateUrl(PENDING_CLICK_URL));
        }
    } catch (e) {
        // the click is still dropped as stale once it is old enough
    }
}

// what the service worker needs when no page is open: the app's own URL (not the worker's scope, which is the
// worker script's folder by default) to open on a click, and the VAPID key to renew an expired subscription
async function saveOptions(vapidPublicKey) {
    if (!('caches' in window)) return;
    try {
        const cache = await caches.open(STATE_CACHE);
        const options = { appUrl: document.baseURI, vapidPublicKey: vapidPublicKey };
        await cache.put(stateUrl(OPTIONS_URL), new Response(JSON.stringify(options), { headers: { 'Content-Type': 'application/json' } }));
    } catch (e) {
        console.warn('[Shiny.Push] could not save the push options for the service worker', e);
    }
}

function stateUrl(path) {
    return new URL(path, self.location.origin).href;
}

function urlB64ToUint8Array(base64String) {
    const padding = '='.repeat((4 - base64String.length % 4) % 4);
    const base64 = (base64String + padding).replace(/-/g, '+').replace(/_/g, '/');
    const rawData = atob(base64);
    const outputArray = new Uint8Array(rawData.length);
    for (let i = 0; i < rawData.length; ++i) {
        outputArray[i] = rawData.charCodeAt(i);
    }
    return outputArray;
}
