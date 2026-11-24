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
            window.diagnosticFixture = { enabled: false, fail: false };
            const previous = ApiClient.ajax;
            ApiClient.ajax = async options => {
                if (!options.url.endsWith('/PlaybackDiagnostics')) return previous(options);
                if (options.type === 'PUT') {
                    if (diagnosticFixture.hold) await new Promise(resolve => diagnosticFixture.release = resolve);
                    if (diagnosticFixture.fail) throw { responseJSON: { message: 'Save failed' } };
                    diagnosticFixture.enabled = JSON.parse(options.data).enabled;
                }
                return { enabled: diagnosticFixture.enabled };
            };
        });
        await page.locator('#starfinLogsTab').click();
        const toggle = page.locator('#playbackDiagnostics');
        await page.waitForFunction(() => !document.querySelector('#playbackDiagnostics').disabled);
        assert.equal(await toggle.isChecked(), false);
        await toggle.check();
        await page.waitForFunction(() => document.querySelector('#playbackDiagnosticsMessage').textContent === 'Playback diagnostics enabled.');
        assert.equal(await page.evaluate(() => diagnosticFixture.enabled), true);
        await page.locator('#logRefresh').click();
        await page.waitForFunction(() => !document.querySelector('#playbackDiagnostics').disabled);
        assert.equal(await toggle.isChecked(), true);
        await page.evaluate(() => diagnosticFixture.fail = true); await toggle.click();
        await page.waitForFunction(() => document.querySelector('#playbackDiagnosticsMessage').textContent.includes('Save failed'));
        assert.equal(await toggle.isChecked(), true);
        await page.evaluate(() => diagnosticFixture.fail = false); await toggle.uncheck();
        await page.waitForFunction(() => document.querySelector('#playbackDiagnosticsMessage').textContent === 'Playback diagnostics disabled.');
        assert.equal(await page.evaluate(() => diagnosticFixture.enabled), false);
        // Reopen before completion, and reopen after completion while hidden.
        // A failed save must reload the server's value instead of the optimistic UI.
        for (const [fail, reopenBeforeCompletion] of [[false, true], [true, true], [false, false]]) {
            const previous = await page.evaluate(() => diagnosticFixture.enabled);
            await page.evaluate(fail => { diagnosticFixture.fail = fail; diagnosticFixture.hold = true; diagnosticFixture.release = null; }, fail);
            await toggle.click();
            await page.waitForFunction(() => typeof diagnosticFixture.release === 'function');
            await page.evaluate(reopen => {
                const config = document.querySelector('#StarfinDvdConfigPage');
                config.dispatchEvent(new Event('pagehide'));
                if (reopen) {
                    config.dispatchEvent(new Event('pageshow'));
                    document.querySelector('#starfinLogsTab').click();
                }
                diagnosticFixture.hold = false;
                diagnosticFixture.release();
            }, reopenBeforeCompletion);
            if (!reopenBeforeCompletion) {
                await page.waitForFunction(previous => diagnosticFixture.enabled !== previous, previous);
                await page.evaluate(() => {
                    document.querySelector('#StarfinDvdConfigPage').dispatchEvent(new Event('pageshow'));
                    document.querySelector('#starfinLogsTab').click();
                });
            }
            await page.waitForFunction(() => !document.querySelector('#playbackDiagnostics').disabled);
            assert.equal(await toggle.isChecked(), fail ? previous : !previous);
            assert.equal(await toggle.isChecked(), await page.evaluate(() => diagnosticFixture.enabled));
        }
        assert.equal(await page.locator('#outputCheckpointMapping').count(), 0);
        assert.deepEqual(errors, []);
        console.log('PASS playback diagnostics UI default, save, refresh, failure rollback and disable');
        console.log('PASS navigation during successful/failed save and reopening after hidden completion');
    } finally { await browser.close(); await new Promise(resolve => server.close(resolve)); }
})().catch(error => { console.error(error); process.exitCode = 1; });
