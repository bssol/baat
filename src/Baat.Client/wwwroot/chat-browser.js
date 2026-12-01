const notificationPreference = 'baat-desktop-notifications';

export function isForeground() {
    return !document.hidden && document.hasFocus();
}

export function watchVisibility(callback) {
    function changed() {
        callback.invokeMethodAsync('VisibilityChanged', isForeground()).catch(() => {});
    }
    document.addEventListener('visibilitychange', changed);
    window.addEventListener('focus', changed);
    window.addEventListener('blur', changed);
    return {
        stop() {
            document.removeEventListener('visibilitychange', changed);
            window.removeEventListener('focus', changed);
            window.removeEventListener('blur', changed);
        }
    };
}

export function atBottom(element) {
    return !element || element.scrollHeight - element.clientHeight - element.scrollTop <= 48;
}

export function scrollToEnd(element) {
    if (element) element.scrollTop = element.scrollHeight;
}

export function reveal(element) {
    element?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
}

export function scrollHeight(element) {
    return element?.scrollHeight ?? 0;
}

export function restoreAfterPrepend(element, height) {
    if (element) element.scrollTop += element.scrollHeight - height;
}

export function notificationsEnabled() {
    try {
        return 'Notification' in window && Notification.permission === 'granted' &&
            localStorage.getItem(notificationPreference) === 'on';
    } catch {
        return false;
    }
}

export async function setNotifications(enabled) {
    if (!('Notification' in window) || !('serviceWorker' in navigator)) return 'unavailable';
    try {
        if (!enabled) {
            localStorage.removeItem(notificationPreference);
            const registration = await navigator.serviceWorker.getRegistration();
            for (const alert of await registration?.getNotifications() ?? []) alert.close();
            return 'off';
        }
        const permission = await Notification.requestPermission();
        if (permission === 'granted') localStorage.setItem(notificationPreference, 'on');
        return permission === 'granted' ? 'granted' : 'denied';
    } catch {
        return 'unavailable';
    }
}

export async function notify(conversation, id) {
    if (isForeground() || !notificationsEnabled()) return;
    try {
        const registration = await navigator.serviceWorker.getRegistration();
        const url = new URL('./?chat=' + encodeURIComponent(id), document.baseURI).href;
        await registration?.showNotification('Baat', {
            body: 'New message in ' + conversation,
            icon: new URL('icon-192.png', document.baseURI).href,
            tag: 'baat-chat-' + id,
            data: { url }
        });
    } catch {
        // The unread indicator and toast stay available when the browser cannot show an alert.
    }
}
