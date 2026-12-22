// Production offline-first PWA service worker for Hypera.Web.Wasm.
self.importScripts('./service-worker-assets.js');
self.addEventListener('install', (event) => event.waitUntil(onInstall(event)));
self.addEventListener('activate', (event) => event.waitUntil(onActivate(event)));
self.addEventListener('fetch', (event) => event.respondWith(onFetch(event)));

const cacheNamePrefix = 'hypera-offline-cache-';
const cacheName = `${cacheNamePrefix}${self.assetsManifest.version}`;
const offlineAssetsInclude = [
  /\.dll$/,
  /\.pdb$/,
  /\.wasm$/,
  /\.html$/,
  /\.js$/,
  /\.json$/,
  /\.css$/,
  /\.woff$/,
  /\.woff2$/,
  /\.png$/,
  /\.jpe?g$/,
  /\.gif$/,
  /\.ico$/,
  /\.blat$/,
  /\.dat$/,
  /\.webmanifest$/
];
const offlineAssetsExclude = [/^service-worker\.js$/, /\.hime$/i];
const base = '/';
const baseUrl = new URL(base, self.origin);
const manifestUrlList = self.assetsManifest.assets.map((asset) => new URL(asset.url, baseUrl).href);

async function onInstall() {
  const assetsRequests = self.assetsManifest.assets
    .filter((asset) => offlineAssetsInclude.some((pattern) => pattern.test(asset.url)))
    .filter((asset) => !offlineAssetsExclude.some((pattern) => pattern.test(asset.url)))
    .map((asset) => new Request(asset.url, { integrity: asset.hash, cache: 'no-cache' }));

  const cache = await caches.open(cacheName);
  await cache.addAll(assetsRequests);
  await self.skipWaiting();
}

async function onActivate() {
  const cacheKeys = await caches.keys();
  await Promise.all(
    cacheKeys
      .filter((key) => key.startsWith(cacheNamePrefix) && key !== cacheName)
      .map((key) => caches.delete(key))
  );
  await self.clients.claim();
}

async function onFetch(event) {
  let cachedResponse = null;
  if (event.request.method === 'GET') {
    const shouldServeIndexHtml =
      event.request.mode === 'navigate' &&
      !manifestUrlList.some((url) => url === event.request.url);
    const request = shouldServeIndexHtml ? 'index.html' : event.request;
    const cache = await caches.open(cacheName);
    cachedResponse = await cache.match(request);
    if (!cachedResponse) {
      const reqUrl = new URL(event.request.url);
      if (reqUrl.origin === self.origin && /\.hime$/i.test(reqUrl.pathname)) {
        const netResponse = await fetch(event.request);
        if (netResponse && netResponse.ok) {
          cache.put(event.request, netResponse.clone()).catch(() => {});
        }
        return netResponse;
      }
    }
  }
  return cachedResponse || fetch(event.request);
}
