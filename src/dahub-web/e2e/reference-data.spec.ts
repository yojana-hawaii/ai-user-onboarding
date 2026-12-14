import { expect, test } from '@playwright/test';

// Synthetic catalog responses test the page; API authorization is covered by backend tests.
test('admin adds a location and sees it immediately at desktop and mobile widths', async ({
  page,
}) => {
  const rows = [{ id: 1, siteCode: 'SYN-1', name: 'Synthetic clinic', isActive: true }];
  let posted: unknown;
  await page.route('**/api/auth/session', (route) =>
    route.fulfill({
      json: { appUserId: 1, displayName: 'Synthetic Admin', permissions: ['templates.manage'] },
    }),
  );
  await page.route('**/api/auth/antiforgery', (route) =>
    route.fulfill({ json: { requestToken: 'synthetic-proof' } }),
  );
  await page.route('**/api/admin/locations**', async (route) => {
    if (route.request().method() === 'POST') {
      posted = route.request().postDataJSON();
      expect(route.request().headers()['x-xsrf-token']).toBe('synthetic-proof');
      rows.push({ id: 2, siteCode: 'SYN-2', name: 'Second clinic', isActive: true });
      await route.fulfill({ status: 201, json: rows[1] });
    } else await route.fulfill({ json: rows });
  });

  await page.goto('/admin/reference-data');
  await expect(page.getByRole('heading', { name: 'Reference data', level: 1 })).toBeVisible();
  await expect(page.getByRole('cell', { name: 'Synthetic clinic' })).toBeVisible();
  await page.getByLabel('Site code').fill('SYN-2');
  await page.getByLabel('Name', { exact: true }).fill('Second clinic');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('cell', { name: 'Second clinic' })).toBeVisible();
  await expect(page.getByRole('status').last()).toHaveText('Saved.');
  expect(posted).toEqual({ siteCode: 'SYN-2', name: 'Second clinic', address: null, phone: null });

  for (const width of [1280, 375]) {
    await page.setViewportSize({ width, height: 800 });
    expect(
      await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
    ).toBe(true);
  }
});
