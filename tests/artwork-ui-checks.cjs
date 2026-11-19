const { chromium } = require('@playwright/test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const server = require('./config-preview.cjs');
(async () => {
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    const browser = await chromium.launch({ channel: 'msedge', headless: true });
    let count = 0;
    const check = (value, text) => { assert.ok(value, text); console.log('PASS:', text); count++; };
    try {
        const page = await browser.newPage({ viewport: { width: 1500, height: 1100 } });
        const errors = []; page.on('pageerror', e => errors.push(e.message));
        let libraries = ['Doctor Who', 'Disney', 'DVD ISO'], custom = {}, fail = false, uploads = 0;
        const data = () => {
            const entry = (name, key) => ({ name, canReset: !!custom[key], imagePath: 'Starfin/Dvd/Images/' + key + '?tag=' + (custom[key] || 'default') });
            return { home: entry('DVD collection', 'Home'), libraries: libraries.map((name, i) => ({ id: 'library-' + i, artwork: entry(name, 'Libraries/library-' + i) })) };
        };
        await page.route('**/Starfin/Dvd/Configuration/Artwork**', async route => {
            if (fail) return route.fulfill({ status: 400, json: { message: 'Choose a valid image.' } });
            const req = route.request(), key = new URL(req.url()).pathname.split('/Artwork/')[1];
            if (req.method() === 'PUT') { uploads++; custom[key] = String(uploads); check(req.postDataBuffer().includes(Buffer.from('name="image"')), 'Upload uses multipart image field'); }
            if (req.method() === 'DELETE') delete custom[key];
            await route.fulfill({ json: data() });
        });
        await page.route('**/Starfin/Dvd/Images/**', async route => {
            assert.equal(route.request().headers().authorization, 'MediaBrowser Token="preview-only"');
            await route.fulfill({ contentType: 'image/png', body: fs.readFileSync('src/Starfin.Dvd.Plugin/Assets/default-library.png') });
        });
        await page.goto(`http://127.0.0.1:${server.address().port}/`);
        await page.locator('#starfinArtworkTab').click();
        await page.locator('#starfinArtworkLibraries .sf-artwork-card').first().waitFor();
        await page.waitForFunction(() => [...document.querySelectorAll('.sf-artwork-preview')].every(i => i.complete && i.naturalWidth));
        check(await page.locator('#starfinArtworkLibraries .sf-artwork-card').count() === 3, 'One artwork card per library');
        check(await page.getByRole('button', { name: 'Reset to default' }).count() === 0, 'Defaults have no reset button');
        check(!await page.locator('#starfinArtworkPanel').innerText().then(t => /Custom artwork|Default artwork\s*\n/.test(t)), 'No artwork status badges');
        await page.screenshot({ path: 'artifacts/ui-checks/artwork-desktop.png', fullPage: true });
        const file = 'src/Starfin.Dvd.Plugin/Assets/default-library.png';
        const chooser = page.waitForEvent('filechooser');
        await page.locator('#starfinArtworkHome').getByRole('button', { name: 'Change image' }).click();
        await (await chooser).setFiles(file);
        await page.getByText('Image updated.', { exact: true }).waitFor();
        check(await page.locator('#starfinArtworkHome').getByRole('button', { name: 'Reset to default' }).count() === 1, 'Custom home image gets reset action');
        check(await page.locator('#starfinArtworkLibraries').getByRole('button', { name: 'Reset to default' }).count() === 0, 'Home upload does not affect library cards');
        await page.getByRole('button', { name: 'Reset to default' }).click();
        await page.getByText('Default image restored.', { exact: true }).waitFor();
        check(!custom.Home, 'Reset restores shared default');
        fail = true;
        await page.locator('#starfinArtworkFile').setInputFiles([]);
        await page.locator('#starfinArtworkFile').setInputFiles(file);
        await page.getByText('Choose a valid image.', { exact: true }).waitFor();
        check(await page.locator('#starfinArtworkHome .sf-artwork-preview').evaluate(i => i.naturalWidth > 0), 'Upload failure leaves current preview intact');
        fail = false;
        await page.setViewportSize({ width: 390, height: 844 });
        check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'Mobile artwork has no horizontal overflow');
        await page.screenshot({ path: 'artifacts/ui-checks/artwork-mobile.png', fullPage: true });
        for (const names of [['Only library'], []]) {
            libraries = names;
            await page.locator('#starfinLibrariesTab').click(); await page.locator('#starfinArtworkTab').click();
            await page.locator('#starfinArtworkLibrarySection').waitFor({ state: 'hidden' });
            check(await page.locator('#starfinArtworkLibraries .sf-artwork-card').count() === 0, 'No library cards with ' + names.length + ' libraries');
        }
        libraries = ['First', 'Second'];
        await page.locator('#starfinLibrariesTab').click(); await page.locator('#starfinArtworkTab').click();
        await page.locator('#starfinArtworkLibrarySection').waitFor({ state: 'visible' });
        check(await page.locator('#starfinArtworkLibraries .sf-artwork-card').count() === 2, 'Library cards reappear with two libraries');
        check(await page.locator('#starfinArtworkHome').getByRole('button', { name: 'Change image' }).isVisible(), 'Home artwork available without libraries');
        check(errors.length === 0, 'No browser script errors');
        console.log(`Passed ${count} artwork browser checks.`);
    } finally { await browser.close(); server.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
