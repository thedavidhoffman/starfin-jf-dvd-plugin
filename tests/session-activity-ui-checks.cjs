const { chromium } = require('@playwright/test');
const assert = require('node:assert/strict');
const server = require('./config-preview.cjs');
(async () => {
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    const browser = await chromium.launch({ channel: 'msedge', headless: true });
    try {
        const page = await browser.newPage();
        const errors = []; page.on('pageerror', e => errors.push(e.message));
        await page.goto(`http://127.0.0.1:${server.address().port}/`);
        await page.evaluate(() => {
            window.activityFixture = { requests: 0, fail: false, sessions: [{ sessionId: 'one', client: {deviceName: '<TV>', client: 'Starfin Roku', deviceId: 'living-room'}, userName: 'David', discName: 'Aladdin', titleNumber: 1, state: 'playing', selectedFilterId: 'none', appliedFilterId: 'none', lastActivityUtc: '2026-11-25T18:00:00Z' }] };
            activityFixture.aborts = 0;
            const previous = window.fetch;
            window.fetch = async (url, options) => {
                if (!url.endsWith('/ActiveSessions')) return previous(url, options);
                if (options.headers.Authorization !== 'MediaBrowser Token="preview-only"') throw new Error('Missing authentication');
                activityFixture.requests++;
                if (activityFixture.hold) await new Promise((resolve, reject) => {
                    const aborted = () => {
                        activityFixture.aborts++;
                        if (!activityFixture.ignoreAbort) reject(new DOMException('Aborted', 'AbortError'));
                    };
                    options.signal.addEventListener('abort', aborted, { once: true });
                    activityFixture.release = () => { options.signal.removeEventListener('abort', aborted); resolve(); };
                });
                if (activityFixture.fail) throw new Error('Offline');
                return new Response(JSON.stringify({ sessions: activityFixture.sessions }), { headers: { 'Content-Type': 'application/json' } });
            };
        });
        await page.locator('#starfinSessionsTab').click();
        const rows = page.locator('#starfinSessionsTable tbody tr');
        await rows.first().waitFor();
        assert.equal(await rows.locator('td').first().innerText(), '<TV> \u00b7 Starfin Roku');
        assert.doesNotMatch(await rows.innerText(), /living-room/, 'raw device ID is intentionally omitted');
        assert.match(await rows.innerText(), /Aladdin · Title 1/);
        assert.equal(await rows.locator('tv').count(), 0, 'client label must be text, not HTML');
        await page.evaluate(() => {
            window.originalActivityRow = document.querySelector('#starfinSessionsTable tbody tr');
            activityFixture.sessions[0].state = 'paused';
        });
        await page.waitForFunction(() => document.querySelector('#starfinSessionsTable').textContent.includes('Paused'));
        assert.equal(await page.evaluate(() => originalActivityRow === document.querySelector('#starfinSessionsTable tbody tr')), true);
        await stalledRefreshRecovers(page, rows);
        await page.evaluate(() => activityFixture.fail = true);
        await page.waitForFunction(() => document.querySelector('#starfinSessionsStatus').textContent.includes('out of date'));
        assert.equal(await rows.count(), 1, 'failed refresh must retain previous snapshot');
        await page.locator('#starfinLibrariesTab').click();
        const requests = await page.evaluate(() => activityFixture.requests);
        await page.waitForTimeout(5200);
        assert.equal(await page.evaluate(() => activityFixture.requests), requests, 'hidden tab must not poll');
        await page.evaluate(() => { activityFixture.fail = false; activityFixture.sessions = []; });
        await page.locator('#starfinSessionsTab').click();
        await page.locator('#starfinSessionsEmpty').waitFor();
        assert.equal(await rows.count(), 0, 'expired sessions must be removed');
        // A response begun before leaving the page cannot overwrite a fresh view.
        await page.evaluate(() => { activityFixture.hold = true; activityFixture.ignoreAbort = true; activityFixture.release = null; document.querySelector('#StarfinDvdConfigPage').dispatchEvent(new Event('pageshow')); });
        await page.locator('#starfinSessionsTab').click();
        await page.waitForFunction(() => !!activityFixture.release);
        const aborts = await page.evaluate(() => activityFixture.aborts);
        await page.evaluate(() => {
            document.querySelector('#StarfinDvdConfigPage').dispatchEvent(new Event('pagehide'));
            activityFixture.sessions = [{sessionId:'late'}]; activityFixture.release(); activityFixture.hold = false;
        });
        await page.waitForTimeout(100);
        assert.equal(await rows.count(), 0, 'late response must be discarded');
        assert.equal(await page.evaluate(() => activityFixture.aborts), aborts + 1, 'leaving the page must cancel its request');
        assert.deepEqual(errors, []);
        console.log('PASS active sessions rendering, safe labels, stable rows, polling, stale failure, expiry and late-response suppression');
    } finally { await browser.close(); await new Promise(resolve => server.close(resolve)); }
})().catch(error => { console.error(error); process.exitCode = 1; });

async function stalledRefreshRecovers(page, rows) {
    await page.evaluate(() => { activityFixture.hold = true; activityFixture.release = null; });
    await page.waitForFunction(() => !!activityFixture.release);
    await page.waitForFunction(() => document.querySelector('#starfinSessionsStatus').textContent.includes('out of date'));
    assert.equal(await page.evaluate(() => activityFixture.aborts), 1, 'deadline must abort the stalled request');
    assert.equal(await rows.count(), 1, 'timeout must preserve the previous snapshot');
    await page.evaluate(() => { activityFixture.hold = false; activityFixture.sessions[0].state = 'playing'; });
    await page.waitForFunction(() => document.querySelector('#starfinSessionsStatus').textContent === '' && document.querySelector('#starfinSessionsTable').textContent.includes('Playing'));
    assert.equal(await page.evaluate(() => originalActivityRow === document.querySelector('#starfinSessionsTable tbody tr')), true, 'recovery must update the existing row');
    console.log('PASS stalled refresh deadline, cancellation, stale warning and automatic recovery');
}
