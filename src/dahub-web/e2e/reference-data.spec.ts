import { expect, test } from '@playwright/test';

// Synthetic catalog responses test the page; API authorization is covered by backend tests.
test.beforeEach(async ({ page }) => {
  await page.route('**/api/auth/session', (route) =>
    route.fulfill({
      json: { appUserId: 1, displayName: 'Synthetic Admin', permissions: ['templates.manage'] },
    }),
  );
  await page.route('**/api/auth/antiforgery', (route) =>
    route.fulfill({ json: { requestToken: 'synthetic-proof' } }),
  );
});

test('admin adds a location and sees it immediately at desktop and mobile widths', async ({
  page,
}) => {
  const rows = [{ id: 1, siteCode: 'SYN-1', name: 'Synthetic clinic', isActive: true }];
  let posted: unknown;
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

test('admin creates a department and sees its OU path in the refreshed list', async ({ page }) => {
  const department = { name: 'Synthetic department', ouPath: 'OU=Synthetic,DC=example,DC=test' };
  const savedDepartment = { ...department, id: 1, isActive: true };
  let created = false;
  await page.route('**/api/admin/locations?*', (route) => route.fulfill({ json: [] }));
  await page.route('**/api/admin/departments**', async (route) => {
    if (route.request().method() === 'POST') {
      expect(route.request().postDataJSON()).toEqual(department);
      created = true;
      await route.fulfill({ status: 201, json: savedDepartment });
    } else {
      await route.fulfill({ json: created ? [savedDepartment] : [] });
    }
  });

  await page.goto('/admin/reference-data');
  await page.getByRole('tab', { name: 'Departments' }).click();
  await page.getByLabel('Name', { exact: true }).fill(department.name);
  await page.getByLabel('OU path').fill(department.ouPath);
  await page.getByRole('button', { name: 'Save' }).click();
  const row = page.getByRole('row').filter({ hasText: department.name });
  await expect(row.getByRole('cell', { name: department.ouPath })).toBeVisible();
  await expect(page.getByRole('status').last()).toHaveText('Saved.');
});

test('admin creates a specialty and deactivates it from the list', async ({ page }) => {
  const specialty = { name: 'Synthetic specialty', description: 'An example specialty' };
  let savedSpecialty: (typeof specialty & { id: number; isActive: boolean }) | undefined;
  await page.route('**/api/admin/locations?*', (route) => route.fulfill({ json: [] }));
  await page.route('**/api/admin/specialties**', async (route) => {
    if (route.request().method() === 'POST') {
      expect(route.request().postDataJSON()).toEqual(specialty);
      savedSpecialty = { ...specialty, id: 1, isActive: true };
      await route.fulfill({ status: 201, json: savedSpecialty });
    } else {
      await route.fulfill({ json: savedSpecialty ? [savedSpecialty] : [] });
    }
  });
  await page.route('**/api/admin/specialties/1/deactivate', async (route) => {
    expect(route.request().method()).toBe('PATCH');
    if (savedSpecialty) savedSpecialty.isActive = false;
    await route.fulfill({ status: 204 });
  });

  await page.goto('/admin/reference-data');
  await page.getByRole('tab', { name: 'Specialties' }).click();
  await page.getByLabel('Name', { exact: true }).fill(specialty.name);
  await page.getByLabel('Description', { exact: true }).fill(specialty.description);
  await page.getByRole('button', { name: 'Save' }).click();
  const row = page.getByRole('row').filter({ hasText: specialty.name });
  await expect(row.getByRole('cell', { name: 'Active', exact: true })).toBeVisible();
  await row.getByRole('button', { name: 'Deactivate' }).click();
  await expect(row.getByRole('cell', { name: 'Inactive', exact: true })).toBeVisible();
  await expect(row.getByRole('button', { name: 'Activate', exact: true })).toBeVisible();
  await expect(page.getByRole('status').last()).toHaveText('Deactivated.');
});
