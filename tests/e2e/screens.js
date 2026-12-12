// Takes the screenshots of the README from the running local stack (light mode), signed in with the local test account.
//   cd tests/e2e && npm install
//   node screens.js http://localhost:2740 ../../docs/images
const { chromium } = require('playwright');
const path = require('path');
const account = require('./test-account.json');

(async () => {
  const base = process.argv[2] || 'http://localhost:2740';
  const out = path.resolve(process.argv[3] || path.join(__dirname, '..', '..', 'docs', 'images'));
  require('fs').mkdirSync(out, { recursive: true });
  let browser;
  try { browser = await chromium.launch({ ...__launchTarget('msedge') }); } catch { browser = await chromium.launch(); }

  const desktop = await browser.newContext({ viewport: { width: 1440, height: 900 }, colorScheme: 'light', locale: 'de-DE' });
  const page = await desktop.newPage();
  await page.goto(base + '/Account/Login');
  await page.fill('#Input_Email', account.email);
  await page.fill('#Input_Password', account.password);
  await Promise.all([page.waitForNavigation(), page.click('button[type=submit]')]);

  // The shell scrolls inside .mat-main: a full screenshot needs a viewport as tall as the content.
  async function shot(url, file, prepare, height) {
    await page.setViewportSize({ width: 1440, height: height || 900 });
    await page.goto(base + url, { waitUntil: 'networkidle' });
    if (prepare) { await prepare(page); }
    await page.waitForTimeout(300);
    await page.screenshot({ path: path.join(out, file) });
    console.log('wrote', file);
  }

  await shot('/', 'dashboard.png');
  await shot('/Tickets', 'tickets.png');
  await shot('/Tickets/Details?id=2', 'ticket.png', null, 1000);
  await shot('/Admin/Forms/Designer?id=1', 'designer.png', null, 1000);
  await shot('/Admin/Forms/Designer?id=1', 'designer-flow.png', async p => { await p.click('[data-view=flow]'); await p.click('.mt-node[data-node="assistent"]'); }, 1000);
  await shot('/Crm/Companies/Edit?id=1', 'company.png');
  await shot('/Admin/Ai', 'ai.png', null, 1000);

  const phone = await browser.newContext({ viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true, colorScheme: 'light', locale: 'de-DE', deviceScaleFactor: 2 });
  const p2 = await phone.newPage();
  await p2.goto(base + '/it-support', { waitUntil: 'networkidle' });
  await p2.screenshot({ path: path.join(out, 'phone-form.png') });
  console.log('wrote phone-form.png');
  await p2.goto(base + '/hilfe', { waitUntil: 'networkidle' });
  await p2.screenshot({ path: path.join(out, 'phone-portal.png') });
  console.log('wrote phone-portal.png');

  await browser.close();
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
