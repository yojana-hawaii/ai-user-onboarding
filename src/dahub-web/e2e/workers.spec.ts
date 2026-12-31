import { expect, test } from '@playwright/test';

// Synthetic directory and worker responses test the pages; API authorization is covered by backend tests.
function session(page: import('@playwright/test').Page, permissions: string[]) {
  return Promise.all([
    page.route('**/api/auth/session', (route) =>
      route.fulfill({ json: { appUserId: 1, displayName: 'Synthetic User', permissions } }),
    ),
    page.route('**/api/auth/antiforgery', (route) =>
      route.fulfill({ json: { requestToken: 'synthetic-proof' } }),
    ),
  ]);
}

const candidate = {
  objectGuid: '10000000-0000-0000-0000-000000000001',
  entraObjectId: '20000000-0000-0000-0000-000000000001',
  givenName: 'Synthetic',
  surname: 'Ready',
  username: 'sready',
  email: 'sready@example.test',
  employmentType: 'FT',
  enabled: true,
  outcome: 'New',
  reasons: [],
  employeeId: null,
};

test('IT imports a ready directory account and sees review reasons', async ({ page }) => {
  await session(page, ['workers.import']);
  let imported = false;
  let posted: unknown;
  await page.route('**/api/workers/directory**', (route) =>
    route.fulfill({
      json: [
        imported ? { ...candidate, outcome: 'AlreadyImported', employeeId: 9 } : candidate,
        {
          ...candidate,
          objectGuid: '10000000-0000-0000-0000-000000000002',
          surname: 'Shared',
          username: 'sshared',
          outcome: 'Review',
          reasons: ['person-match'],
        },
      ],
    }),
  );
  await page.route('**/api/workers/import', async (route) => {
    expect(route.request().headers()['x-xsrf-token']).toBe('synthetic-proof');
    posted = route.request().postDataJSON();
    imported = true;
    await route.fulfill({
      json: [{ objectGuid: candidate.objectGuid, outcome: 'Created', reasons: [], employeeId: 9 }],
    });
  });

  await page.goto('/workers/import');
  await expect(
    page.getByRole('heading', { name: 'Import existing workers', level: 1 }),
  ).toBeVisible();
  await expect(page.getByRole('link', { name: 'Worker import' })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Worker verification' })).toHaveCount(0);
  await expect(
    page.getByText('Needs review: An app record already uses this identity'),
  ).toBeVisible();
  await expect(page.getByLabel('Select Synthetic Shared')).toBeDisabled();
  await page.getByLabel('Select Synthetic Ready').check();
  await page.getByRole('button', { name: 'Import 1 selected' }).click();
  await expect(page.getByRole('status').last()).toHaveText(
    'Imported 1 worker for HR verification.',
  );
  await expect(page.getByText('Already imported')).toBeVisible();
  expect(posted).toEqual({ objectGuids: [candidate.objectGuid] });
});

test('HR verifies an imported worker', async ({ page }) => {
  await session(page, ['workers.verify', 'requests.submit']);
  let verified = false;
  let posted: unknown;
  await page.route('**/api/workers/pending', (route) =>
    route.fulfill({
      json: verified
        ? []
        : [
            {
              id: 7,
              legalFirstName: 'Synthetic',
              legalLastName: 'Ready',
              preferredName: null,
              username: 'sready',
              email: 'sready@example.test',
              employmentType: 'FT',
              managerId: null,
              startDate: null,
              endDate: null,
              importedAt: '2026-12-18T00:00:00Z',
            },
          ],
    }),
  );
  await page.route('**/api/onboarding/lookups', (route) =>
    route.fulfill({
      json: {
        locations: [{ id: 1, label: 'Synthetic clinic' }],
        departments: [{ id: 2, label: 'Synthetic medical' }],
        jobTitles: [{ id: 3, label: 'Synthetic nurse' }],
        specialties: [],
      },
    }),
  );
  await page.route('**/api/workers/7/verify', async (route) => {
    expect(route.request().headers()['x-xsrf-token']).toBe('synthetic-proof');
    posted = route.request().postDataJSON();
    verified = true;
    await route.fulfill({ json: { id: 7, verificationStatus: 'Verified' } });
  });

  await page.goto('/workers/verification');
  await page.getByRole('button', { name: 'Verify' }).click();
  await expect(page.getByRole('heading', { name: 'Verify sready' })).toBeVisible();
  await page.getByLabel('Start date').fill('2019-03-04');
  await page.getByLabel('Primary department').selectOption({ label: 'Synthetic medical' });
  await page.getByLabel('Primary location').selectOption({ label: 'Synthetic clinic' });
  await page.getByLabel('Primary job title').selectOption({ label: 'Synthetic nurse' });
  await page.getByLabel('Worker type').selectOption('PT');
  await page.getByLabel('I confirm this worker has no manager').check();
  await page.getByRole('button', { name: 'Confirm verification' }).click();
  await expect(page.getByRole('status').last()).toHaveText('sready is HR-verified.');
  await expect(
    page.getByText('No imported workers are waiting for HR verification.'),
  ).toBeVisible();
  expect(posted).toMatchObject({
    employmentType: 'PT',
    startDate: '2019-03-04',
    departmentId: 2,
    locationId: 1,
    jobTitleId: 3,
    managerId: null,
    noManager: true,
  });
});
