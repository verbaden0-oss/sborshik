/* Дополнение к сервис-воркеру Workbox (importScripts): уведомления Stride. */

/* Push от сервера напоминаний: { title, body, url, tag }. */
self.addEventListener('push', (event) => {
  let data = {}
  try {
    data = event.data ? event.data.json() : {}
  } catch (e) {
    data = { body: event.data ? event.data.text() : '' }
  }
  const title = data.title || 'Stride'
  const tag = data.tag || 'stride-reminder'
  if ('setAppBadge' in self.navigator) {
    self.navigator.setAppBadge(1).catch(() => undefined)
  }
  event.waitUntil(
    (async () => {
      let existing = []
      try {
        existing = await self.registration.getNotifications({ tag })
      } catch {
        // Matching tags still replace notifications in browsers that support tags but not lookup.
      }
      for (const notification of existing) notification.close()
      await self.registration.showNotification(title, {
        body: data.body || '',
        icon: '/icons/icon-192.png',
        badge: '/icons/icon-192.png',
        tag,
        renotify: existing.length === 0,
        data: { url: data.url || '/today' },
      })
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
