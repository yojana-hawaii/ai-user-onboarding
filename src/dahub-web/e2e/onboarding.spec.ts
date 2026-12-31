import { expect, test } from '@playwright/test';

// Synthetic catalog, template and employee responses test the wizard; API authorization and
// persistence are covered by backend tests.
const permissions = ['requests.submit', 'workers.verify'];

test('HR completes the three-step new-hire wizard', async ({ page }) => {
  await page.route('**/api/auth/session', (route) =>
    route.fulfill({ json: { appUserId: 1, displayName: 'Synthetic HR', permissions } }),
  );
  await page.route('**/api/auth/antiforgery', (route) =>
    route.fulfill({ json: { requestToken: 'synthetic-proof' } }),
  );
  await page.route('**/api/employees/preview-username**', (route) => {
    const url = new URL(route.request().url());
    const first = url.searchParams.get('firstName') ?? '';
    const last = url.searchParams.get('lastName') ?? '';
    return route.fulfill({ json: { username: (first[0] + last).toLowerCase() } });
  });
  await page.route('**/api/employees?**', (route) => {
    expect(new URL(route.request().url()).searchParams.get('status')).toBe('Active');
    return route.fulfill({
      json: {
        items: [
          {
            id: 10,
            legalFirstName: 'Synthetic',
            legalLastName: 'Manager',
            preferredName: null,
            username: 'smanager',
          },
        ],
      },
    });
  });
  // The second catalog load reflects an admin change: a new location and a retired specialty.
  let lookupLoads = 0;
  await page.route('**/api/onboarding/lookups', (route) => {
    lookupLoads++;
    return route.fulfill({
      json: {
        departments: [{ id: 1, label: 'Synthetic medical' }],
        locations:
          lookupLoads === 1
            ? [{ id: 1, label: 'Synthetic clinic' }]
            : [
                { id: 1, label: 'Synthetic clinic' },
                { id: 2, label: 'Synthetic annex' },
              ],
        jobTitles: [{ id: 1, label: 'Synthetic nurse' }],
        specialties: lookupLoads === 1 ? [{ id: 1, label: 'Synthetic pediatrics' }] : [],
      },
    });
  });
  let previewed: unknown;
  await page.route('**/api/onboarding/preview', async (route) => {
    expect(route.request().headers()['x-xsrf-token']).toBe('synthetic-proof');
    previewed = route.request().postDataJSON();
    await route.fulfill({
      json: {
        templates: [
          {
            id: 2,
            name: 'Medical nurses',
            version: 3,
            matchedOn: 'Department: Synthetic medical, JobTitle: Synthetic nurse',
            groups: [
              {
                groupType: 'Entra_Group',
                groupName: 'Synthetic nurses',
                groupIdentifier: '00000000-0000-0000-0000-0000000000aa',
                isRequired: false,
              },
            ],
          },
        ],
        m365LicenseSku: 'O365_BUSINESS_PREMIUM',
        licenseRequiresReview: false,
        ehrAccessRequired: true,
      },
    });
  });
  let submitted: unknown;
  await page.route('**/api/onboarding/requests', async (route) => {
    expect(route.request().headers()['x-xsrf-token']).toBe('synthetic-proof');
    submitted = route.request().postDataJSON();
    await route.fulfill({
      status: 201,
      json: { requestId: 41, username: 'jdoe', email: 'jdoe@example.test' },
    });
  });

  await page.goto('/onboarding');
  await expect(page.getByRole('heading', { name: 'Onboarding', level: 1 })).toBeVisible();
  await page.getByRole('button', { name: 'Next' }).click();
  await expect(page.getByRole('status')).toHaveText('Legal first and last names are required.');

  await page.getByLabel('Legal first name').fill('Jane');
  await page.getByLabel('Legal last name').fill('Doe');
  await expect(page.getByLabel('Suggested username')).toHaveValue('jdoe');
  await page.getByLabel('Worker type').selectOption('Contractor');
  await page.getByLabel('Start date').fill('2027-01-11');
  await page.getByRole('searchbox', { name: 'Manager' }).fill('Synthetic');
  await page.getByLabel('Manager matches').selectOption({ label: 'Synthetic Manager (smanager)' });
  await page.getByRole('button', { name: 'Next' }).click();

  await expect(
    page.getByRole('heading', { name: 'Step 2: Role and access profile' }),
  ).toBeVisible();
  await expect(page.getByLabel('Synthetic pediatrics')).toBeVisible();
  await expect(page.getByLabel('Synthetic annex')).toHaveCount(0);
  await page.getByRole('button', { name: 'Next' }).click();
  await expect(page.getByRole('status')).toHaveText('Choose at least one department.');
  await page.getByLabel('Synthetic medical').check();
  await page.getByLabel('Synthetic clinic').check();
  await page.getByLabel('Synthetic nurse').check();
  await page.getByLabel('Synthetic pediatrics').check();

  // Reopening step 2 shows the admin's catalog change and drops the retired specialty.
  await page.getByRole('button', { name: 'Back' }).click();
  await page.getByRole('button', { name: 'Next' }).click();
  await expect(page.getByLabel('Synthetic annex')).toBeVisible();
  await expect(page.getByLabel('Synthetic pediatrics')).toHaveCount(0);
  await page.getByLabel('Synthetic annex').check();
  await page.locator('#locations-primary-2').check();
  await page.getByRole('button', { name: 'Next' }).click();

  await expect(page.getByRole('heading', { name: 'Medical nurses (version 3)' })).toBeVisible();
  await expect(
    page.getByText('Matched on: Department: Synthetic medical, JobTitle: Synthetic nurse'),
  ).toBeVisible();
  await expect(page.getByText('Entra_Group: Synthetic nurses')).toBeVisible();
  expect(previewed).toEqual({
    departments: [{ id: 1, isPrimary: true }],
    locations: [
      { id: 1, isPrimary: false },
      { id: 2, isPrimary: true },
    ],
    jobTitles: [{ id: 1, isPrimary: true }],
    specialties: [],
  });

  await page.getByRole('button', { name: 'Submit request' }).click();
  await expect(page.getByRole('heading', { name: 'Request submitted' })).toBeVisible();
  await expect(page.getByText('Request 41 for jdoe (jdoe@example.test)')).toBeVisible();
  expect(submitted).toMatchObject({
    legalFirstName: 'Jane',
    legalLastName: 'Doe',
    employmentType: 'Contractor',
    startDate: '2027-01-11',
    endAt: null,
    managerId: 10,
    noManager: false,
    reviewedTemplates: [{ id: 2, version: 3 }],
  });
});

test('a manager without HR verification authority cannot open the wizard', async ({ page }) => {
  await page.route('**/api/auth/session', (route) =>
    route.fulfill({
      json: { appUserId: 1, displayName: 'Synthetic Manager', permissions: ['requests.submit'] },
    }),
  );
  await page.route('**/api/auth/antiforgery', (route) =>
    route.fulfill({ json: { requestToken: 'synthetic-proof' } }),
  );
  await page.goto('/onboarding');
  await expect(page).toHaveURL(/\/forbidden$/);
});
