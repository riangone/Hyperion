const PushNotifications = {
    vapidPublicKey: null,
    serverStatus: null,
    _registrationPromise: null,

    isIos() {
        const ua = navigator.userAgent || '';
        return /iPad|iPhone|iPod/.test(ua) ||
            (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
    },

    isStandalone() {
        return (window.matchMedia && window.matchMedia('(display-mode: standalone)').matches) ||
            window.navigator.standalone === true;
    },

    isIosNotStandalone() {
        return this.isIos() && !this.isStandalone();
    },

    async ensureRegistration() {
        if (!('serviceWorker' in navigator)) {
            throw new Error('Service Worker is not supported');
        }
        if (!this._registrationPromise) {
            this._registrationPromise = navigator.serviceWorker
                .register('/sw.js', { scope: '/' })
                .then(() => navigator.serviceWorker.ready)
                .catch((err) => {
                    this._registrationPromise = null;
                    throw err;
                });
        }
        return this._registrationPromise;
    },

    async ensureVapidPublicKey() {
        if (this.vapidPublicKey) {
            return this.vapidPublicKey;
        }
        const response = await fetch('/api/notifications/vapid-public-key');
        if (!response.ok) {
            throw new Error(`Failed to fetch VAPID key (HTTP ${response.status})`);
        }
        const data = await response.json();
        if (!data || !data.publicKey) {
            throw new Error('Server VAPID public key is not configured');
        }
        this.vapidPublicKey = data.publicKey;
        return this.vapidPublicKey;
    },

    async fetchStatus() {
        try {
            const response = await fetch('/api/notifications/status');
            if (!response.ok) return null;
            this.serverStatus = await response.json();
            return this.serverStatus;
        } catch (err) {
            console.warn('[Push] Failed to fetch status:', err);
            return null;
        }
    },

    async init() {
        console.log('[Push] Initializing...');
        if (this.isIosNotStandalone()) {
            this.updateUI('IosNotStandalone');
            return;
        }
        if (!('serviceWorker' in navigator) || !('PushManager' in window) || !('Notification' in window)) {
            console.warn('[Push] Push messaging is not supported');
            this.updateUI('Unsupported');
            return;
        }

        try {
            const [, status, registration] = await Promise.all([
                this.ensureVapidPublicKey().catch(() => null),
                this.fetchStatus(),
                this.ensureRegistration()
            ]);

            if (!this.vapidPublicKey || (status && !status.configured)) {
                this.updateUI('NotConfigured');
                return;
            }

            const subscription = await registration.pushManager.getSubscription();
            if (subscription) {
                const existingKey = subscription.options && subscription.options.applicationServerKey
                    ? new Uint8Array(subscription.options.applicationServerKey)
                    : null;
                const expectedKey = this.urlBase64ToUint8Array(this.vapidPublicKey);
                const keyMatches = existingKey &&
                    existingKey.length === expectedKey.length &&
                    existingKey.every((v, i) => v === expectedKey[i]);

                if (!keyMatches) {
                    console.warn('[Push] VAPID key mismatch, resubscribing...');
                    await subscription.unsubscribe();
                    await this.subscribeUser();
                } else {
                    await this.sendSubscriptionToServer(subscription);
                    await this.fetchStatus();
                    this.updateUI('Subscribed');
                }
            } else if (Notification.permission === 'granted') {
                console.log('[Push] Permission granted but no subscription found, subscribing...');
                await this.subscribeUser();
            } else {
                this.updateUI(Notification.permission);
            }
        } catch (err) {
            console.error('[Push] Initialization failed:', err);
            this.updateUI('Failed', err.message);
        }
    },

    async requestPermission() {
        if (this.isIosNotStandalone()) {
            this.updateUI('IosNotStandalone');
            return 'default';
        }
        if (!('serviceWorker' in navigator) || !('PushManager' in window) || !('Notification' in window)) {
            this.updateUI('Unsupported');
            return 'denied';
        }

        console.log('[Push] Requesting permission...');
        const permission = await Notification.requestPermission();
        this.updateUI(permission);
        if (permission === 'granted') {
            await this.subscribeUser();
        }
        return permission;
    },

    async subscribeUser() {
        try {
            console.log('[Push] Subscribing user...');
            const vapidKey = await this.ensureVapidPublicKey();
            const registration = await this.ensureRegistration();

            const subscription = await registration.pushManager.subscribe({
                userVisibleOnly: true,
                applicationServerKey: this.urlBase64ToUint8Array(vapidKey)
            });

            await this.sendSubscriptionToServer(subscription);
            await this.fetchStatus();
            console.log('[Push] User is subscribed to Web Push');
            this.updateUI('Subscribed');
            return true;
        } catch (err) {
            console.error('[Push] Failed to subscribe the user:', err);
            this.updateUI('Failed', err.message);
            return false;
        }
    },

    async sendSubscriptionToServer(subscription) {
        const subJson = subscription.toJSON();
        if (!subJson || !subJson.endpoint || !subJson.keys || !subJson.keys.p256dh || !subJson.keys.auth) {
            throw new Error('Browser push subscription is missing required keys');
        }
        const response = await fetch('/api/notifications/subscribe', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                endpoint: subJson.endpoint,
                p256dh: subJson.keys.p256dh,
                auth: subJson.keys.auth
            })
        });
        if (!response.ok) {
            throw new Error(`Failed to send subscription to server (HTTP ${response.status})`);
        }
        return response.json();
    },

    async resyncSubscription() {
        if (this.isIosNotStandalone()) {
            this.updateUI('IosNotStandalone');
            return false;
        }
        if (!('serviceWorker' in navigator) || !('PushManager' in window) || !('Notification' in window)) {
            this.updateUI('Unsupported');
            return false;
        }

        const resyncBtn = document.getElementById('push-resync-btn');
        const origText = resyncBtn ? resyncBtn.innerText : '';
        if (resyncBtn) {
            resyncBtn.disabled = true;
            resyncBtn.innerText = 'Syncing...';
        }

        try {
            if (Notification.permission !== 'granted') {
                const perm = await this.requestPermission();
                return perm === 'granted';
            }
            this.vapidPublicKey = null;
            await this.ensureVapidPublicKey();
            const registration = await this.ensureRegistration();
            const existing = await registration.pushManager.getSubscription();
            if (existing) {
                await existing.unsubscribe();
            }
            return await this.subscribeUser();
        } catch (err) {
            console.error('[Push] Resync failed:', err);
            this.updateUI('Failed', err.message);
            return false;
        } finally {
            if (resyncBtn) {
                resyncBtn.disabled = false;
                resyncBtn.innerText = origText || 'Resync';
            }
        }
    },

    async unsubscribeUser() {
        const disableBtn = document.getElementById('push-disable-btn');
        if (disableBtn) disableBtn.disabled = true;
        try {
            const registration = await this.ensureRegistration();
            const subscription = await registration.pushManager.getSubscription();
            if (subscription) {
                const endpoint = subscription.endpoint;
                await fetch('/api/notifications/unsubscribe', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ endpoint })
                });
                await subscription.unsubscribe();
                console.log('[Push] User is unsubscribed');
            }
            await this.fetchStatus();
            this.updateUI(Notification.permission === 'denied' ? 'denied' : 'default');
        } catch (err) {
            console.error('[Push] Error unsubscribing:', err);
            this.updateUI('Failed', err.message);
        } finally {
            if (disableBtn) disableBtn.disabled = false;
        }
    },

    async sendTestNotification() {
        const testBtn = document.getElementById('push-test-btn');
        const statusEl = document.getElementById('push-status-text');
        const origText = testBtn ? testBtn.innerText : 'Test';
        if (testBtn) {
            testBtn.disabled = true;
            testBtn.innerText = 'Sending...';
        }
        try {
            const response = await fetch('/api/notifications/test', { method: 'POST' });
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            const res = await response.json();
            console.log('[Push] Test result:', res);
            await this.fetchStatus();

            if (testBtn) {
                if (res.succeeded > 0) {
                    testBtn.innerText = `Sent (${res.succeeded}/${res.total})`;
                } else if (res.total === 0) {
                    testBtn.innerText = 'No device (0)';
                } else {
                    testBtn.innerText = `Failed (${res.failed + res.removed}/${res.total})`;
                }
                setTimeout(() => {
                    testBtn.innerText = origText;
                    testBtn.disabled = false;
                }, 3000);
            }

            if (statusEl) {
                if (res.succeeded > 0) {
                    statusEl.innerText = `Test notification delivered to ${res.succeeded}/${res.total} device(s).`;
                } else if (res.errors && res.errors.length > 0) {
                    statusEl.innerText = `Delivery issue: ${res.errors[0]}`;
                } else if (res.total === 0) {
                    statusEl.innerText = 'No registered devices for this account. Click Enable or Resync.';
                }
            }
        } catch (err) {
            console.error('[Push] Test notification failed:', err);
            if (testBtn) {
                testBtn.innerText = 'Failed';
                setTimeout(() => {
                    testBtn.innerText = origText;
                    testBtn.disabled = false;
                }, 3000);
            }
            if (statusEl) {
                statusEl.innerText = `Test failed: ${err.message}`;
            }
        }
    },

    updateUI(status, detailMessage = null) {
        console.log('[Push] Status update:', status);
        const toggleBtn = document.getElementById('push-toggle-btn');
        const testBtn = document.getElementById('push-test-btn');
        const disableBtn = document.getElementById('push-disable-btn');
        const resyncBtn = document.getElementById('push-resync-btn');
        const statusEl = document.getElementById('push-status-text');

        const deviceCount = this.serverStatus && typeof this.serverStatus.subscriptionCount === 'number'
            ? this.serverStatus.subscriptionCount
            : null;
        const deviceSuffix = deviceCount !== null ? ` (${deviceCount} device${deviceCount === 1 ? '' : 's'})` : '';
        const subjectWarning = this.serverStatus && this.serverStatus.configured && !this.serverStatus.subjectValid
            ? ' [Warning: VAPID subject is invalid]'
            : '';

        if (toggleBtn) {
            toggleBtn.classList.remove('btn-primary', 'btn-success', 'btn-error', 'btn-warning', 'btn-ghost');
        }

        if (status === 'Subscribed' || status === 'granted') {
            if (toggleBtn) {
                toggleBtn.innerText = 'Enabled';
                toggleBtn.classList.add('btn-success');
                toggleBtn.disabled = true;
            }
            if (testBtn) testBtn.classList.remove('hidden');
            if (disableBtn) disableBtn.classList.remove('hidden');
            if (resyncBtn) resyncBtn.classList.remove('hidden');
            if (statusEl) {
                statusEl.innerText = `Push notifications active${deviceSuffix}.${subjectWarning}`;
            }
        } else if (status === 'denied') {
            if (toggleBtn) {
                toggleBtn.innerText = 'Blocked';
                toggleBtn.classList.add('btn-error');
                toggleBtn.disabled = true;
            }
            if (testBtn) testBtn.classList.add('hidden');
            if (disableBtn) disableBtn.classList.add('hidden');
            if (resyncBtn) resyncBtn.classList.add('hidden');
            if (statusEl) {
                statusEl.innerText = 'Notification permission is blocked in browser/OS settings.';
            }
        } else if (status === 'IosNotStandalone') {
            if (toggleBtn) {
                toggleBtn.innerText = 'Add to Home Screen';
                toggleBtn.classList.add('btn-warning');
                toggleBtn.disabled = true;
            }
            if (testBtn) testBtn.classList.add('hidden');
            if (disableBtn) disableBtn.classList.add('hidden');
            if (resyncBtn) resyncBtn.classList.add('hidden');
            if (statusEl) {
                statusEl.innerText = 'iOS Safari requires adding this app to your Home Screen (Share → Add to Home Screen) before enabling Push Notifications.';
            }
        } else if (status === 'Unsupported') {
            if (toggleBtn) {
                toggleBtn.innerText = 'Unsupported';
                toggleBtn.classList.add('btn-ghost');
                toggleBtn.disabled = true;
            }
            if (testBtn) testBtn.classList.add('hidden');
            if (disableBtn) disableBtn.classList.add('hidden');
            if (resyncBtn) resyncBtn.classList.add('hidden');
            if (statusEl) {
                statusEl.innerText = 'This browser does not support Web Push notifications.';
            }
        } else if (status === 'NotConfigured') {
            if (toggleBtn) {
                toggleBtn.innerText = 'Unavailable';
                toggleBtn.classList.add('btn-ghost');
                toggleBtn.disabled = true;
            }
            if (testBtn) testBtn.classList.add('hidden');
            if (disableBtn) disableBtn.classList.add('hidden');
            if (resyncBtn) resyncBtn.classList.add('hidden');
            if (statusEl) {
                statusEl.innerText = 'Server VAPID keys are not configured.';
            }
        } else if (status === 'Failed') {
            if (toggleBtn) {
                toggleBtn.innerText = 'Retry';
                toggleBtn.classList.add('btn-primary');
                toggleBtn.disabled = false;
            }
            if (testBtn) testBtn.classList.add('hidden');
            if (disableBtn) disableBtn.classList.add('hidden');
            if (resyncBtn) resyncBtn.classList.remove('hidden');
            if (statusEl) {
                statusEl.innerText = detailMessage
                    ? `Subscription failed: ${detailMessage}`
                    : 'Failed to enable push notifications. Please retry.';
            }
        } else {
            // 'default' or initial state
            if (toggleBtn) {
                toggleBtn.innerText = 'Enable';
                toggleBtn.classList.add('btn-primary');
                toggleBtn.disabled = false;
            }
            if (testBtn) testBtn.classList.add('hidden');
            if (disableBtn) disableBtn.classList.add('hidden');
            if (resyncBtn) resyncBtn.classList.add('hidden');
            if (statusEl) {
                statusEl.innerText = deviceCount
                    ? `Not enabled on this device${deviceSuffix}.${subjectWarning}`
                    : `Click Enable to receive push notifications on this device.${subjectWarning}`;
            }
        }
    },

    urlBase64ToUint8Array(base64String) {
        const padding = '='.repeat((4 - (base64String.length % 4)) % 4);
        const base64 = (base64String + padding)
            .replace(/-/g, '+')
            .replace(/_/g, '/');

        const rawData = window.atob(base64);
        const outputArray = new Uint8Array(rawData.length);

        for (let i = 0; i < rawData.length; ++i) {
            outputArray[i] = rawData.charCodeAt(i);
        }
        return outputArray;
    }
};

window.PushNotifications = PushNotifications;
