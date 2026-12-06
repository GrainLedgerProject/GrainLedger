const { chromium } = require('/tmp/grainledger-playwright-assignment/node_modules/playwright');
const fs = require('fs');
const path = require('path');
const out = __dirname;
(async () => {
  const fixture = JSON.parse(fs.readFileSync('/tmp/grainledger-browser-assignment-session.json'));
  const browser = await chromium.launch({ executablePath: '/usr/bin/chromium', headless: true, args: ['--no-sandbox'] });
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
  const responses = [];
  page.on('response', async response => {
    if (response.url().includes('/api/export-containers/') && response.request().method() !== 'GET') {
      responses.push({ method: response.request().method(), url: response.url(), status: response.status(), body: await response.text().catch(() => '') });
    }
  });
  const capture = async name => {
    fs.writeFileSync(path.join(out, name + '.txt'), await page.locator('body').innerText());
    await page.screenshot({ path: path.join(out, name + '.png'), fullPage: true });
  };
  try {
    await page.goto('http://127.0.0.1:25653/__browser/session/containerCustomer');
    await page.goto('http://127.0.0.1:25654/sign-in?google=complete');
    await page.waitForFunction(() => !location.pathname.includes('sign-in'));
    await page.getByText('Test User').first().waitFor();
    await page.goto(fixture.containerExecution.uiUrl + '/dossier');
    await page.locator('textarea').waitFor();
    await capture('01-before-hold');
    await page.locator('textarea').fill('Synthetic suspected residue risk: Playwright ST-19');
    await page.getByRole('button', {name: /Ban hành HOLD|Place HOLD/}).click();
    await page.getByText('Synthetic suspected residue risk: Playwright ST-19').first().waitFor();
    await capture('02-hold-placed');
    await page.goto('http://127.0.0.1:25653/__browser/session/containerExport');
    await page.goto('http://127.0.0.1:25654/sign-in?google=complete');
    await page.waitForFunction(() => !location.pathname.includes('sign-in'));
    await page.getByText('Test User').first().waitFor();
    await page.goto(fixture.containerExecution.uiUrl + '/loading');
    await page.waitForLoadState('networkidle');
    await capture('03-export-loading');
    fs.writeFileSync(path.join(out, 'controls.json'), JSON.stringify(await page.locator('input,textarea,select,button').evaluateAll(es => es.map(e => ({tag:e.tagName,placeholder:e.placeholder,text:e.innerText,type:e.type,disabled:e.disabled}))),null,2));
  } finally {
    fs.writeFileSync(path.join(out, 'mutation-responses.json'), JSON.stringify(responses, null, 2));
    await browser.close();
  }
})().catch(e => { console.error(e); process.exitCode = 1; });
