import { expect, test } from '@playwright/test';

// Synthetic rehire responses test the pages; API authorization and history rules are covered by backend tests.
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
  id: 7,
  legalFirstName: 'Synthetic',
  legalLastName: 'Returning',
  preferredName: null,
  username: 'sreturn',
  status: 'Offboarded',
  pendingPeriodId: null,
};
const firstPeriod = {
  id: 20,
  employmentType: 'FT',
  startDate: '2024-01-02',
  endAt: null,
  accountId: 11,
  rehire: false,
  accountDecision: null,
  accountDecisionByUPN: null,
  accountDecisionAt: null,
  accountDecisionReason: null,
  createdAt: '2024-01-02T00:00:00Z',
};
const history = {
  id: 7,
  legalFirstName: 'Synthetic',
  legalLastName: 'Returning',
  username: 'sreturn',
  employmentType: 'FT',
  status: 'Offboarded',
  verificationStatus: 'Verified',
  pendingPeriodId: null,
  periods: [firstPeriod],
  accounts: [
    {
      id: 10,
      username: 'sreturnretired',
      email: 'sreturnretired@example.test',
      adObjectGuid: null,
      entraObjectId: null,
      linkedAt: '2023-01-02T00:00:00Z',
      retiredAt: '2023-06-01T00:00:00Z',
    },
    {
      id: 11,
      username: 'sreturn',
      email: 'sreturn@example.test',
      adObjectGuid: null,
      entraObjectId: null,
      linkedAt: '2024-01-02T00:00:00Z',
      retiredAt: null,
    },
  ],
  proposedAccess: {
    templates: [{ id: 1, name: 'Former department access', matchedOn: 'Department: Former' }],
    groups: [],
    m365LicenseSku: 'sku',
    licenseRequiresReview: false,
    ehrAccessRequired: false,
  },
};
const rehirePeriod = {
  ...firstPeriod,
  id: 21,
  employmentType: 'Contractor',
  accountId: null,
  rehire: true,
};
const rehired = {
  ...history,
  employmentType: 'Contractor',
  status: 'PendingOnboard',
  pendingPeriodId: 21,
  periods: [firstPeriod, rehirePeriod],
  proposedAccess: {
    ...history.proposedAccess,
    templates: [{ id: 2, name: 'Medical access', matchedOn: 'Department: Synthetic medical' }],
  },
};

test('HR starts a rehire period and sees freshly evaluated access', async ({ page }) => {
  await session(page, ['workers.verify', 'requests.submit']);
  let posted: unknown;
  await page.route('**/api/workers/rehires**', (route) =>
    route.fulfill({ json: [{ ...candidate, pendingPeriodId: posted ? 21 : null }] }),
  );
  await page.route('**/api/workers/7/history', (route) => route.fulfill({ json: history }));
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
  await page.route('**/api/workers/7/rehire', async (route) => {
    expect(route.request().headers()['x-xsrf-token']).toBe('synthetic-proof');
    posted = route.request().postDataJSON();
    await route.fulfill({ status: 201, json: rehired });
  });

  await page.goto('/workers/rehire');
  await expect(page.getByRole('heading', { name: 'Rehire workers', level: 1 })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Rehire', exact: true })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Rehire accounts' })).toHaveCount(0);
  await page.getByRole('button', { name: 'History' }).click();
  await expect(page.getByText('Former department access')).toBeVisible();
  await expect(page.getByRole('cell', { name: 'sreturnretired@example.test' })).toBeVisible();

  await page.getByLabel('Worker type').selectOption('Contractor');
  await page.getByLabel('Start date').fill('2027-02-01');
  await page.getByLabel('Primary department').selectOption('2');
  await page.getByLabel('Primary location').selectOption('1');
  await page.getByLabel('Primary job title').selectOption('3');
  await page.getByLabel('I confirm this worker has no manager').check();
  await page.getByRole('button', { name: 'Start rehire' }).click();
  await expect(page.getByRole('status').last()).toHaveText(
    'sreturn has a new employment period. IT now records the account decision.',
  );
  await expect(page.getByText('Medical access')).toBeVisible();
  await expect(page.getByRole('cell', { name: 'Rehire #21' })).toBeVisible();
  await expect(page.getByRole('cell', { name: 'Waiting for IT' })).toBeVisible();
  expect(posted).toEqual({
    employmentType: 'Contractor',
    startDate: '2027-02-01',
    endDate: null,
    departmentId: 2,
    locationId: 1,
    jobTitleId: 3,
    specialtyId: null,
    managerId: null,
    noManager: true,
  });
});

test('IT records reuse of the worker’s own account with a reason', async ({ page }) => {
  await session(page, ['workers.import']);
  let posted: unknown;
  await page.route('**/api/workers/rehires**', (route) =>
    route.fulfill({
      json: posted ? [] : [{ ...candidate, status: 'PendingOnboard', pendingPeriodId: 21 }],
    }),
  );
  await page.route('**/api/workers/7/history', (route) => route.fulfill({ json: rehired }));
  await page.route('**/api/workers/periods/21/account-decision', async (route) => {
    expect(route.request().headers()['x-xsrf-token']).toBe('synthetic-proof');
    posted = route.request().postDataJSON();
    await route.fulfill({
      json: {
        ...rehired,
        pendingPeriodId: null,
        periods: [
          firstPeriod,
          {
            ...rehirePeriod,
            accountId: 11,
            accountDecision: 'Reuse',
            accountDecisionByUPN: 'AppUser:1',
            accountDecisionAt: '2027-01-15T20:00:00Z',
            accountDecisionReason: 'Returning within a year',
          },
        ],
      },
    });
  });

  await page.goto('/workers/rehire-accounts');
  await expect(
    page.getByRole('heading', { name: 'Rehire account decisions', level: 1 }),
  ).toBeVisible();
  await expect(page.getByRole('link', { name: 'Rehire accounts' })).toBeVisible();
  await page.getByRole('button', { name: 'History' }).click();
  await expect(page.getByLabel('Start date')).toHaveCount(0);
  await page.getByLabel("Reuse one of this worker's accounts").check();
  // Retired accounts are not offered for reuse.
  await expect(page.getByLabel('Account to reuse').locator('option')).toHaveText([
    'Choose…',
    'sreturn (sreturn@example.test)',
  ]);
  await page.getByLabel('Account to reuse').selectOption('11');
  await page.getByLabel('Reason (no patient information)').fill('Returning within a year');
  await page.getByRole('button', { name: 'Record decision' }).click();
  await expect(page.getByRole('status').last()).toHaveText('Reuse recorded for sreturn.');
  await expect(page.getByRole('cell', { name: 'Reuse by AppUser:1' })).toBeVisible();
  await expect(page.getByRole('cell', { name: 'Returning within a year' })).toBeVisible();
  expect(posted).toEqual({ decision: 'Reuse', accountId: 11, reason: 'Returning within a year' });
});
