import { expect, test, type Page } from '@playwright/test';

// Synthetic API responses test the page; authorization and the overlap rule are covered by backend tests.
const medical = {
  id: 1,
  name: 'Synthetic medical',
  description: null,
  departmentId: 1,
  locationId: null,
  jobTitleId: null,
  specialtyId: null,
  m365LicenseSku: 'synthetic-e3',
  ehrAccessRequired: true,
  version: 1,
  isActive: true,
  groups: [
    {
      id: 10,
      groupType: 'AD_Security',
      groupName: 'Required group',
      groupIdentifier: 'required',
      isRequired: true,
    },
  ],
};

async function mockCatalogs(page: Page) {
  await page.route('**/api/auth/session', (route) =>
    route.fulfill({
      json: { appUserId: 1, displayName: 'Synthetic Admin', permissions: ['templates.manage'] },
    }),
  );
  await page.route('**/api/auth/antiforgery', (route) =>
    route.fulfill({ json: { requestToken: 'synthetic-proof' } }),
  );
  await page.route('**/api/admin/departments?*', (route) =>
    route.fulfill({ json: [{ id: 1, name: 'Synthetic medical', isActive: true }] }),
  );
  await page.route('**/api/admin/locations?*', (route) =>
    route.fulfill({
      json: [{ id: 1, siteCode: 'SYN-1', name: 'Synthetic clinic', isActive: true }],
    }),
  );
  await page.route('**/api/admin/job-titles?*', (route) => route.fulfill({ json: [] }));
  await page.route('**/api/admin/specialties?*', (route) => route.fulfill({ json: [] }));
}

test('admin creates a template with a group and sees overlap feedback at desktop and mobile widths', async ({
  page,
}) => {
  await mockCatalogs(page);
  const rows: unknown[] = [medical];
  let posted: Record<string, unknown> | undefined;
  await page.route('**/api/admin/access-templates?*', (route) => route.fulfill({ json: rows }));
  await page.route('**/api/admin/access-templates', async (route) => {
    posted = route.request().postDataJSON();
    expect(route.request().headers()['x-xsrf-token']).toBe('synthetic-proof');
    if (posted?.['departmentId'] === 1 && posted?.['locationId'] === null) {
      await route.fulfill({
        status: 409,
        json: {
          type: 'urn:dahub:template:duplicate-criteria',
          conflictingTemplate: { id: 1, name: 'Synthetic medical' },
        },
      });
      return;
    }
    const created = { ...medical, id: 2, name: 'Synthetic clinic', locationId: 1, groups: [] };
    rows.push(created);
    await route.fulfill({
      status: 201,
      json: { template: created, overlaps: [{ id: 1, name: 'Synthetic medical' }] },
    });
  });

  await page.goto('/admin/access-templates');
  await expect(page.getByRole('heading', { name: 'Access templates', level: 1 })).toBeVisible();
  await expect(page.getByRole('cell', { name: 'Department: Synthetic medical' })).toBeVisible();
  await page.getByLabel('Name', { exact: true }).fill('Synthetic clinic');
  await page.getByLabel('Department', { exact: true }).selectOption({ label: 'Synthetic medical' });
  await page.getByLabel('Microsoft 365 license SKU').fill('synthetic-e3');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('status').last()).toContainText(
    'Active template "Synthetic medical" already uses these criteria.',
  );

  await page
    .getByLabel('Location', { exact: true })
    .selectOption({ label: 'SYN-1 · Synthetic clinic' });
  await page.getByRole('button', { name: 'Add group' }).click();
  await page.getByLabel('Type').selectOption('Entra_Group');
  await page.getByLabel('Group name').fill('Synthetic clinic staff');
  await page.getByLabel('Group identifier').fill('synthetic-clinic-staff');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('status').last()).toHaveText('Saved.');
  await expect(page.getByRole('note')).toContainText('Partial overlap with Synthetic medical');
  await expect(page.getByRole('cell', { name: 'Synthetic clinic', exact: true })).toBeVisible();
  expect(posted).toMatchObject({
    name: 'Synthetic clinic',
    departmentId: 1,
    locationId: 1,
    groups: [
      {
        groupType: 'Entra_Group',
        groupName: 'Synthetic clinic staff',
        groupIdentifier: 'synthetic-clinic-staff',
        isRequired: false,
      },
    ],
  });

  for (const width of [1280, 375]) {
    await page.setViewportSize({ width, height: 800 });
    expect(
      await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
    ).toBe(true);
  }
});

test('saved required groups cannot be removed from the edit form', async ({ page }) => {
  await mockCatalogs(page);
  let updated: Record<string, unknown> | undefined;
  await page.route('**/api/admin/access-templates?*', (route) =>
    route.fulfill({ json: [medical] }),
  );
  await page.route('**/api/admin/access-templates/1', async (route) => {
    expect(route.request().method()).toBe('PUT');
    updated = route.request().postDataJSON();
    await route.fulfill({ json: { template: { ...medical, version: 2 }, overlaps: [] } });
  });

  await page.goto('/admin/access-templates');
  await page
    .getByRole('row')
    .filter({ hasText: 'Synthetic medical' })
    .getByRole('button', { name: 'Edit' })
    .click();
  await expect(page.getByRole('heading', { name: 'Edit template (version 1)' })).toBeVisible();
  await expect(page.getByText('Required group — cannot be removed')).toBeVisible();
  await expect(page.getByRole('button', { name: /Remove group/ })).toHaveCount(0);
  await expect(page.getByLabel('Group identifier')).toBeDisabled();
  await page.getByLabel('Group name').fill('Renamed required group');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('status').last()).toHaveText('Saved.');
  expect(updated).toMatchObject({
    version: 1,
    groups: [{ id: 10, groupName: 'Renamed required group', isRequired: true }],
  });
});

test('admin imports a CSV file and sees rejected rows', async ({ page }) => {
  await mockCatalogs(page);
  await page.route('**/api/admin/access-templates?*', (route) =>
    route.fulfill({ json: [medical] }),
  );
  let body = '';
  await page.route('**/api/admin/access-templates/import', async (route) => {
    body = route.request().postData() ?? '';
    expect(route.request().headers()['content-type']).toBe('text/csv');
    await route.fulfill({
      json: {
        imported: [{ line: 2, id: 3, name: 'Imported', overlaps: [] }],
        rejected: [{ line: 3, message: "Department 'Missing' does not exist." }],
      },
    });
  });

  await page.goto('/admin/access-templates');
  const csv = 'Name,Description\r\nImported,\r\nMissing,\r\n';
  await page.getByLabel('Import templates (CSV, up to 512 KiB)').setInputFiles({
    name: 'templates.csv',
    mimeType: 'text/csv',
    buffer: Buffer.from(csv),
  });
  await expect(page.getByRole('status').last()).toHaveText(
    'Imported 1 templates; 1 rows rejected.',
  );
  await expect(page.getByRole('list', { name: 'Rejected rows' })).toContainText(
    "Line 3: Department 'Missing' does not exist.",
  );
  expect(body).toBe(csv);
});

test('admin previews matched templates and combined groups for a hypothetical profile', async ({
  page,
}) => {
  await mockCatalogs(page);
  await page.route('**/api/admin/access-templates?*', (route) =>
    route.fulfill({ json: [medical] }),
  );
  const profiles: Record<string, unknown>[] = [];
  await page.route('**/api/admin/access-templates/preview', async (route) => {
    expect(route.request().method()).toBe('POST');
    expect(route.request().headers()['x-xsrf-token']).toBe('synthetic-proof');
    const profile = route.request().postDataJSON() as Record<string, unknown>;
    profiles.push(profile);
    const templates =
      profile['departmentId'] === 1
        ? [
            {
              id: 1,
              name: 'Synthetic medical',
              m365LicenseSku: 'synthetic-e3',
              ehrAccessRequired: true,
              matchedOn: 'Department: Synthetic medical',
            },
          ]
        : [];
    await route.fulfill({
      json: {
        templates,
        groups: templates.length
          ? [
              {
                groupType: 'AD_Security',
                groupName: 'Required group',
                groupIdentifier: 'required',
                isRequired: true,
                templateIds: [1],
              },
            ]
          : [],
        m365LicenseSku: templates.length ? 'synthetic-e3' : null,
        candidateLicenseSkus: templates.map((x) => x.m365LicenseSku),
        licenseRequiresReview: false,
        ehrAccessRequired: templates.length > 0,
      },
    });
  });

  await page.goto('/admin/access-templates');
  await page.getByLabel('Preview department').selectOption({ label: 'Synthetic medical' });
  const matched = page.getByRole('list', { name: 'Matched templates' });
  await expect(matched).toContainText('Synthetic medical');
  await expect(matched).toContainText('Department: Synthetic medical');
  await expect(page.getByRole('list', { name: 'Combined groups' })).toContainText(
    'AD_Security: Required group (required)',
  );
  await expect(page.getByText('Microsoft 365 license: synthetic-e3')).toBeVisible();
  await expect(page.getByText('EHR access: Required')).toBeVisible();

  await page.getByLabel('Preview location').selectOption({ label: 'SYN-1 · Synthetic clinic' });
  await expect.poll(() => profiles.length).toBe(2);
  expect(profiles[1]).toEqual({
    departmentId: 1,
    locationId: 1,
    jobTitleId: null,
    specialtyId: null,
  });
  await page.getByLabel('Preview department').selectOption({ label: 'No department' });
  await expect(page.getByText('No active templates match this profile.')).toBeVisible();

  for (const width of [1280, 375]) {
    await page.setViewportSize({ width, height: 800 });
    expect(
      await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
    ).toBe(true);
  }
});
