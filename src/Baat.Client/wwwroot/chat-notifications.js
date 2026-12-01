self.addEventListener('notificationclick', event => {
    event.notification.close();
    const url = event.notification.data?.url;
    if (!url || new URL(url).origin !== self.location.origin) return;

    event.waitUntil((async () => {
        const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
        const tab = windows.find(client => client.url.startsWith(self.registration.scope));
        if (tab) {
            const destination = await tab.navigate(url);
            await destination?.focus();
        } else {
            await self.clients.openWindow(url);
        }
    })());
});
