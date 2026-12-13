/* Дополнение к сервис-воркеру Workbox (importScripts): уведомления Stride. */

// The window commits this grant only after an addressed registration was acknowledged.
function pushAllowed(message) {
  if (!message?.ownerId || !message.bindingId || !message.notification) return Promise.resolve(false)
  return new Promise(resolve => {
    const open = self.indexedDB.open('stride')
    open.onupgradeneeded = () => open.transaction.abort() // never create/upgrade the application DB here
    open.onerror = open.onblocked = () => resolve(false)
    open.onsuccess = () => {
      const db = open.result
      if (!db.objectStoreNames.contains('_sync')) { db.close(); resolve(false); return }
      const tx = db.transaction('_sync'), store = tx.objectStore('_sync')
      const owner = store.get('owner'), binding = store.get('push:binding')
      tx.onabort = tx.onerror = () => { db.close(); resolve(false) }
      tx.oncomplete = () => {
        db.close()
        try { const b = JSON.parse(binding.result?.value ?? 'null'); resolve(owner.result?.value === message.ownerId && b?.active === true && b.ownerId === message.ownerId && b.bindingId === message.bindingId) } catch { resolve(false) }
      }
    }
  }).catch(() => false)
}

self.addEventListener('push', (event) => {
  let data = {}
  try {
    data = event.data ? event.data.json() : {}
  } catch (e) {
    data = { body: event.data ? event.data.text() : '' }
  }
  event.waitUntil(
    (async () => {
      if (!await pushAllowed(data)) return
      const message = data.notification, title = message.title || 'Stride', tag = message.tag || 'stride-reminder'
      let existing = []
      try {
        existing = await self.registration.getNotifications({ tag })
      } catch {
        // Matching tags still replace notifications in browsers that support tags but not lookup.
      }
      if (!await pushAllowed(data)) return
      for (const notification of existing) notification.close()
      await self.registration.showNotification(title, {
        body: message.body || '',
        icon: '/icons/icon-192.png',
        badge: '/icons/icon-192.png',
        tag,
        renotify: existing.length === 0,
        data: { url: message.url || '/today', bindingId: data.bindingId },
      })
      if (!await pushAllowed(data)) {
        for (const n of await self.registration.getNotifications({ tag })) if (n.data?.bindingId === data.bindingId) n.close()
      } else if ('setAppBadge' in self.navigator) self.navigator.setAppBadge(1).catch(() => undefined)
    })(),
  )
})

/* Касание уведомления — открыть приложение (или переключиться на открытое окно). */
self.addEventListener('notificationclick', (event) => {
  event.notification.close()
  if ('clearAppBadge' in self.navigator) {
    self.navigator.clearAppBadge().catch(() => undefined)
  }
  const url = (event.notification.data && event.notification.data.url) || '/today'
  event.waitUntil(
    self.clients.matchAll({ type: 'window', includeUncontrolled: true }).then((clients) => {
      for (const client of clients) {
        if ('focus' in client) {
          client.navigate(url).catch(() => undefined)
          return client.focus()
        }
      }
      return self.clients.openWindow(url)
    }),
  )
})
