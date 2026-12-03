const { chromium, expect } = require('@playwright/test');
const server = require('./config-preview.cjs');

async function refreshScanStatus(page, state) {
    await page.evaluate(state => sessionStorage.setItem('scanState', state), state);
    await page.reload();
    await expect(page.locator('#libraryScan')).toBeVisible();
}

async function completeScan(page, state, stage) {
    await page.evaluate(({ state, stage }) => {
        previewScan = { ...previewScan, running: false, state, stage, processed: 9, failed: state === 'failed' ? 1 : 0 };
    }, { state, stage });
    await expect(page.locator('#libraryScanStatus')).toHaveText(
        `DVD ISO · ${stage} · 9/9 ISO files · ${state === 'failed' ? 1 : 0} failed`
    );
    await expect(page.locator('#libraryScanPanel')).toBeVisible();
    await expect(page.locator('#libraryScanProgress')).toBeHidden();
}

async function checkRefreshAndCompletion(page) {
    await refreshScanStatus(page, 'running');
    await expect(page.locator('#libraryScanProgress')).toBeVisible();
    await completeScan(page, 'completed', 'Scan complete');

    // The fixture still returns the same completed job after the reload.
    await refreshScanStatus(page, 'completed');
    await expect(page.locator('#libraryScanPanel')).toBeHidden();
    console.log('PASS: Reload shows active progress and clears the observed completion');
}

async function checkLibrarySwitch(page) {
    await refreshScanStatus(page, 'running');
    await completeScan(page, 'failed', 'Cannot read ISO');
    await page.locator('#librarySelect').selectOption('library-two');
    await expect(page.locator('#libraryScanPanel')).toBeHidden();
    await page.locator('#librarySelect').selectOption('library-one');
    await expect(page.locator('#libraryScanPanel')).toBeHidden();
    console.log('PASS: Switching libraries clears an observed failure');
}

async function checkFolderSave(page) {
    await refreshScanStatus(page, 'idle');
    await page.locator('#libraryScan').click();
    await expect(page.locator('#libraryScanProgress')).toBeVisible();
    await page.locator('#libraryCancel').click();
    await expect(page.locator('#libraryScanStatus')).toContainText('Scan cancelled');
    await expect(page.locator('#libraryScanPanel')).toBeVisible();

    await page.locator('#libraryManage').click();
    await page.locator('#libraryAdd').click();
    await page.getByRole('button', { name: 'Use this folder' }).click();
    await expect(page.locator('#libraryScanPanel')).toBeVisible();
    await page.locator('#librarySave').click();
    await expect(page.locator('#libraryFoldersDialog')).toBeHidden();
    await expect(page.locator('#librarySelect')).toHaveValue('library-one');
    await expect(page.locator('#libraryScanPanel')).toBeHidden();
    console.log('PASS: Saving a folder clears an observed cancellation in the same library');
}

async function checkLibraryDropdown(page) {
    await refreshScanStatus(page, 'idle');
    const dropdown = page.locator('#librarySelect');
    await expect(dropdown.locator('option')).toHaveText(['DVD ISO', 'Other DVDs', 'TV']);
    await expect(dropdown).toHaveValue('library-one');

    await dropdown.selectOption('library-two');
    await page.evaluate(() => {
        document.querySelector('#StarfinDvdConfigPage').dispatchEvent(new Event('pageshow'));
    });
    await expect(page.locator('#libraryScan')).toBeEnabled();
    await expect(dropdown).toHaveValue('library-two');

    await page.locator('#libraryManage').click();
    await page.getByRole('button', { name: 'Remove library Other DVDs' }).click();
    await page.locator('#librarySave').click();
    await expect(page.locator('#libraryFoldersDialog')).toBeHidden();
    await expect(dropdown.locator('option')).toHaveText(['DVD ISO', 'TV']);
    await expect(dropdown).toHaveValue('library-one');
    console.log('PASS: Library dropdown retains selection across refresh and falls back to the first alphabetical library');
}

async function main() {
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    const browser = await chromium.launch({ channel: 'msedge', headless: true });
    try {
        const page = await browser.newPage();
        await page.addInitScript(() => {
            // Seed the server fixture before the preview dispatches the Jellyfin pageshow event.
            window.addEventListener('DOMContentLoaded', () => {
                fixture.catalog.libraries.push(
                    { id: 'library-two', name: 'Other DVDs', path: 'X:\\Other DVDs', enabled: true, discs: [] },
                    { id: 'library-three', name: 'TV', path: 'X:\\TV', enabled: true, discs: [] }
                );
                const state = sessionStorage.getItem('scanState');
                if (state !== 'running' && state !== 'completed') return;
                const running = state === 'running';
                previewScan = {
                    jobId: 'job', libraryId: 'library-one', state, running, total: 9,
                    processed: running ? 1 : 9, stage: running ? 'Scanning disc' : 'Scan complete'
                };
            });
        });
        await page.goto(`http://127.0.0.1:${server.address().port}`);
        await checkRefreshAndCompletion(page);
        await checkLibrarySwitch(page);
        await checkFolderSave(page);
        await checkLibraryDropdown(page);
    } finally {
        await browser.close();
    }
}

main().catch(error => {
    console.error(error);
    process.exitCode = 1;
}).finally(() => server.close());
