import { expect, test } from '@playwright/test';

// Synthetic approvals test the page; routing, authority and persistence are covered by backend tests.
const pending = (id: number, last: string) => ({
  id,
  requestId: 40 + id,
  revision: 1,
  requestType: 'Onboarding',
  isUrgent: false,
  escalationLevel: 0,
  actingAs: 'Manager',
  routedAt: '2030-03-01T18:00:00Z',
  reminderAt: '2030-03-03T18:00:00Z',
  expiresAt: '2030-03-04T18:00:00Z',
  snapshot: {
    worker: {
      legalFirstName: 'Jane',
      legalLastName: last,
      preferredName: null,
      employmentType: 'FT',
      startDate: '2030-03-10',
      requestedEndAt: null,
    },
    assignments: {
      departments: [{ id: 1, name: 'Synthetic medical', isPrimary: true }],
      locations: [{ id: 1, name: 'Synthetic clinic', isPrimary: true }],
      jobTitles: [{ id: 1, name: 'Synthetic nurse', isPrimary: true }],
      specialties: [],
    },
    access: {
      templates: [{ id: 1, name: 'All staff', version: 1, matchedOn: 'All employees' }],
      groups: [{ groupType: 'AD_Security', groupName: 'Synthetic staff', isRequired: true }],
      m365LicenseSku: 'O365_BUSINESS_ESSENTIALS',
      licenseRequiresReview: false,
      ehrAccessRequired: false,
    },
  },
});

test('a manager approves and rejects pending requests', async ({ page }) => {
  await page.route('**/api/auth/session', (route) =>
    route.fulfill({
      json: {
        appUserId: 2,
        displayName: 'Synthetic Manager',
        permissions: ['requests.view.own', 'approvals.action'],
      },
    }),
  );
  await page.route('**/api/auth/antiforgery', (route) =>
    route.fulfill({ json: { requestToken: 'synthetic-proof' } }),
  );
  await page.route('**/api/approvals', (route) =>
    route.fulfill({ json: [pending(1, 'Alpha'), pending(2, 'Bravo')] }),
  );
  const decisions: unknown[] = [];
  await page.route('**/api/approvals/*/decision', async (route) => {
    expect(route.request().headers()['x-xsrf-token']).toBe('synthetic-proof');
    decisions.push({
      url: new URL(route.request().url()).pathname,
      ...route.request().postDataJSON(),
    });
    await route.fulfill({ json: {} });
  });

  await page.goto('/approvals');
  await expect(page.getByRole('heading', { name: 'Approvals', level: 1 })).toBeVisible();
  const alpha = page.getByRole('article', { name: 'Onboarding: Jane Alpha (revision 1)' });
  await expect(alpha.getByText('All staff (version 1): All employees')).toBeVisible();
  await expect(alpha.getByText('AD_Security: Synthetic staff')).toBeVisible();

  await alpha.getByLabel('Comment (optional)').fill('Start date confirmed');
  await alpha.getByRole('button', { name: 'Approve' }).click();
  await expect(page.getByRole('status')).toHaveText('Jane Alpha approved.');
  await expect(alpha).toHaveCount(0);

  const bravo = page.getByRole('article', { name: 'Onboarding: Jane Bravo (revision 1)' });
  await bravo.getByRole('button', { name: 'Reject' }).click();
  await expect(page.getByRole('status')).toHaveText('Jane Bravo rejected.');
  await expect(page.getByText('No approvals are waiting for you.')).toBeVisible();
  expect(decisions).toEqual([
    { url: '/api/approvals/1/decision', decision: 'Approved', comments: 'Start date confirmed' },
    { url: '/api/approvals/2/decision', decision: 'Rejected', comments: null },
  ]);
});

test('a user without approval authority cannot open approvals', async ({ page }) => {
  await page.route('**/api/auth/session', (route) =>
    route.fulfill({
      json: { appUserId: 6, displayName: 'Synthetic IT', permissions: ['provisioning.execute'] },
    }),
  );
  await page.route('**/api/auth/antiforgery', (route) =>
    route.fulfill({ json: { requestToken: 'synthetic-proof' } }),
  );
  await page.goto('/approvals');
  await expect(page).toHaveURL(/\/forbidden$/);
});
