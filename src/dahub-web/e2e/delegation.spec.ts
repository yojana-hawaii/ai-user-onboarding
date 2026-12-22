import { expect, test } from '@playwright/test';

// Synthetic delegation responses test the pages; API authorization is covered by backend tests.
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

const delegation = {
  id: 9,
  delegateUserId: 2,
  delegateName: 'Synthetic delegate',
  assignedByUPN: 'AppUser:1',
  startsAt: '2030-04-01T18:00:00Z',
  endsAt: '2030-04-03T03:00:00Z',
  createdAt: '2030-03-01T00:00:00Z',
  revokedAt: null,
  revokedByUPN: null,
  status: 'Scheduled',
};

test('a manager assigns and revokes their own delegate in Honolulu time', async ({ page }) => {
  await session(page, ['approvals.delegate.own', 'approvals.action']);
  let rows: (typeof delegation)[] = [];
  let posted: unknown;
  await page.route('**/api/delegations/delegates**', (route) =>
    route.fulfill({ json: [{ id: 2, displayName: 'Synthetic delegate' }] }),
  );
  await page.route('**/api/delegations/9/revoke', async (route) => {
    expect(route.request().headers()['x-xsrf-token']).toBe('synthetic-proof');
    rows = [{ ...delegation, status: 'Revoked', revokedAt: '2030-03-02T00:00:00Z' }];
    await route.fulfill({ json: { id: 9 } });
  });
  await page.route(/\/api\/delegations(\?.*)?$/, async (route) => {
    if (route.request().method() === 'POST') {
      expect(route.request().headers()['x-xsrf-token']).toBe('synthetic-proof');
      posted = route.request().postDataJSON();
      rows = [delegation];
      await route.fulfill({ status: 201, json: { id: 9 } });
      return;
    }
    await route.fulfill({
      json: { managerEmployeeId: 200, managerName: 'Synthetic Alpha', delegations: rows },
    });
  });

  await page.goto('/approvals/delegation');
  await expect(page.getByRole('heading', { name: 'Approval delegation', level: 1 })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Approval delegation' })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Delegation backup' })).toHaveCount(0);
  await expect(page.getByText('No delegations yet.')).toBeVisible();
  await page.getByRole('button', { name: 'Find' }).click();
  await page.getByLabel('Delegate', { exact: true }).selectOption({ label: 'Synthetic delegate' });
  await page.getByLabel('Starts (Honolulu time)').fill('2030-04-01T08:00');
  await page.getByLabel('Ends (Honolulu time)').fill('2030-04-02T17:00');
  await page.getByRole('button', { name: 'Assign delegate' }).click();
  await expect(page.getByRole('status').last()).toHaveText('Delegate assigned.');
  expect(posted).toEqual({
    managerEmployeeId: 200,
    delegateUserId: 2,
    startsAt: '2030-04-01T18:00:00.000Z',
    endsAt: '2030-04-03T03:00:00.000Z',
  });
  const row = page.getByRole('row', { name: /Synthetic delegate/ });
  await expect(row).toContainText(/Apr 1, 2030, 8:00\sAM HST/);
  await expect(row).toContainText(/Apr 2, 2030, 5:00\sPM HST/);
  await row.getByRole('button', { name: 'Revoke' }).click();
  await expect(page.getByRole('status').last()).toHaveText(
    'Delegation to Synthetic delegate revoked.',
  );
  await expect(row).toContainText('Revoked');
  await expect(row.getByRole('button', { name: 'Revoke' })).toHaveCount(0);
});

test('HR chooses a manager before assigning a backup delegate', async ({ page }) => {
  await session(page, ['approvals.delegate.manage']);
  await page.route('**/api/delegations/managers**', (route) =>
    route.fulfill({ json: [{ id: 201, name: 'Synthetic Bravo', username: 'sbravo' }] }),
  );
  await page.route(/\/api\/delegations\?managerId=201$/, (route) =>
    route.fulfill({
      json: { managerEmployeeId: 201, managerName: 'Synthetic Bravo', delegations: [] },
    }),
  );

  await page.goto('/admin/delegations');
  await expect(page.getByRole('heading', { name: 'Delegation backup', level: 1 })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Approval delegation' })).toHaveCount(0);
  await page.getByLabel('Find manager').fill('bravo');
  await page.getByRole('button', { name: 'Find' }).click();
  await page
    .getByLabel('Manager', { exact: true })
    .selectOption({ label: 'Synthetic Bravo (sbravo)' });
  await expect(
    page.getByRole('heading', { name: 'Delegations for Synthetic Bravo' }),
  ).toBeVisible();
  await expect(page.getByText('No delegations yet.')).toBeVisible();
});
