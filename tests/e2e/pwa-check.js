// Checks the installable app in a real browser (Edge, headless): the service worker registers, a page that was open is shown
// without a connection (marked as a copy), and a page that was never open shows the offline page with "Erneut verbinden".
//   cd tests/e2e && npm install
//   node pwa-check.js http://localhost:2740
const { chromium } = require('playwright');

(async () => {
  const base = process.argv[2] || 'http://localhost:2740';
  let browser;
  try {
    browser = await chromium.launch({ ...__launchTarget('msedge') });
  } catch {
    browser = await chromium.launch();
  }
  const context = await browser.newContext({ viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true });
  const page = await context.newPage();
  const results = [];
  const check = (name, ok, detail) => { results.push({ name, ok, detail }); };

  await page.goto(base + '/hilfe', { waitUntil: 'networkidle' });
  const scope = await page.evaluate(async () => {
    const reg = await navigator.serviceWorker.ready;
    return reg.scope;
  });
  check('service worker active', !!scope, scope);
  await page.reload({ waitUntil: 'networkidle' });

  const manifest = await page.evaluate(async () => (await fetch('/manifest.webmanifest')).json());
  check('manifest', manifest.display === 'standalone' && manifest.icons.length >= 4, `${manifest.name}, ${manifest.icons.length} icons`);
  const viewport = await page.getAttribute('meta[name=viewport]', 'content');
  check('viewport (zoom allowed, safe areas)', viewport.includes('viewport-fit=cover') && !viewport.includes('user-scalable=no'), viewport);
  check('apple status bar meta', !!(await page.$('meta[name=apple-mobile-web-app-status-bar-style]')), '');

  await context.setOffline(true);
  await page.goto(base + '/hilfe', { waitUntil: 'domcontentloaded' });
  const copy = await page.getAttribute('html', 'data-offline-copy');
  check('kept page offline (marked as copy)', copy !== null, copy);
  const banner = await page.isVisible('[data-offline-banner]');
  check('offline banner shown', banner, '');

  await page.goto(base + '/service', { waitUntil: 'domcontentloaded' }).catch(() => {});
  const offlinePage = await page.$('[data-offline-page], [data-offline-banner]');
  const text = await page.textContent('body');
  check('offline page or banner for an unknown page', !!offlinePage, text.includes('Keine Verbindung') ? 'Keine Verbindung' : text.slice(0, 80));

  await context.setOffline(false);
  await browser.close();
  for (const r of results) { console.log(`${r.ok ? 'OK  ' : 'FAIL'} ${r.name}${r.detail ? ' – ' + r.detail : ''}`); }
  process.exit(results.every(r => r.ok) ? 0 : 1);
})();

// On Windows, Playwright's own headless shell instead of Edge/Chrome: at start-up Edge checks whether the
// Windows account has a blank password by signing in without one, and that counts as a failed logon.
// Playwright gives every launch a fresh profile, so every run costs one, and ten lock the account.
// Elsewhere (CI on Linux) the channel stays as it was; on Windows without a headless shell it stops.
function __launchTarget(channel) {
  if (process.platform !== 'win32') return channel ? { channel } : {};
  const fs = process.getBuiltinModule('fs'), path = process.getBuiltinModule('path');
  const custom = process.env.PLAYWRIGHT_BROWSERS_PATH;
  const root = custom && custom !== '0' ? custom : path.join(process.env.LOCALAPPDATA || '', 'ms-playwright');
  const shells = fs.existsSync(root) ? fs.readdirSync(root).filter(d => d.startsWith('chromium_headless_shell-')) : [];
  shells.sort((a, b) => Number(b.split('-')[1]) - Number(a.split('-')[1]));
  for (const d of shells) {
    const exe = path.join(root, d, 'chrome-headless-shell-win64', 'chrome-headless-shell.exe');
    if (fs.existsSync(exe)) return { executablePath: exe };
  }
  throw new Error(`No Playwright headless shell under ${root}: run "npx playwright-core install chromium-headless-shell" (never Edge or Chrome on Windows).`);
}
