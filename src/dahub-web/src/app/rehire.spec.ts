import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ActivatedRoute } from '@angular/router';
import { describe, expect, it } from 'vitest';
import { Rehire, WorkerHistory } from './rehire';

function setup(mode: 'hr' | 'it') {
  TestBed.configureTestingModule({
    imports: [Rehire],
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      { provide: ActivatedRoute, useValue: { snapshot: { data: { mode } } } },
    ],
  });
  const fixture = TestBed.createComponent(Rehire);
  return { fixture, page: fixture.componentInstance, http: TestBed.inject(HttpTestingController) };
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
const lookups = {
  locations: [{ id: 1, label: 'Synthetic clinic' }],
  departments: [{ id: 2, label: 'Synthetic medical' }],
  jobTitles: [{ id: 3, label: 'Synthetic nurse' }],
  specialties: [{ id: 4, label: 'Synthetic pediatrics' }],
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
const history: WorkerHistory = {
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
const rehired: WorkerHistory = {
  ...history,
  employmentType: 'Contractor',
  status: 'PendingOnboard',
  pendingPeriodId: 21,
  periods: [
    firstPeriod,
    { ...firstPeriod, id: 21, employmentType: 'Contractor', accountId: null, rehire: true },
  ],
  proposedAccess: {
    ...history.proposedAccess,
    templates: [],
    licenseRequiresReview: true,
    ehrAccessRequired: true,
  },
};

describe('Rehire', () => {
  it('lets HR start a period with confirmed assignments and shows fresh access', () => {
    const { fixture, page, http } = setup('hr');
    http.expectOne('/api/workers/rehires').flush([candidate]);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    expect(element.querySelector('h1')?.textContent).toContain('Rehire workers');
    expect(element.textContent).toContain('sreturn');

    page.open(7);
    http.expectOne('/api/workers/7/history').flush(history);
    http.expectOne('/api/onboarding/lookups').flush(lookups);
    fixture.detectChanges();
    expect(element.textContent).toContain('Former department access');
    expect(element.textContent).toContain('First #20');
    expect(element.textContent).toContain('2023-06-01');
    expect(page.accountName(history, null)).toBe('Not selected');
    expect(page.accountName(history, 99)).toBe('#99');

    page.rehire();
    expect(page.message()).toBe('Start date is required.');
    page.set('startDate', '2027-02-01');
    page.rehire();
    expect(page.message()).toBe('Choose a primary department, location and job title.');
    page.set('departmentId', '2');
    page.set('locationId', '1');
    page.set('jobTitleId', '3');
    page.rehire();
    expect(page.message()).toBe('Select a manager or confirm that the worker has none.');
    page.managerTerm.set(' Lead ');
    page.findManagers();
    http.expectOne('/api/employees?search=Lead&pageSize=25').flush({
      items: [
        { id: 7, legalFirstName: 'Synthetic', legalLastName: 'Returning', username: 'sreturn' },
        { id: 8, legalFirstName: 'Synthetic', legalLastName: 'Lead', username: 'slead' },
      ],
    });
    expect(page.managers().map((manager) => manager.id)).toEqual([8]);
    page.set('managerId', '8');
    page.set('employmentType', 'Contractor');
    page.rehire();
    const request = http.expectOne('/api/workers/7/rehire');
    expect(request.request.body).toEqual({
      employmentType: 'Contractor',
      startDate: '2027-02-01',
      endDate: null,
      departmentId: 2,
      locationId: 1,
      jobTitleId: 3,
      specialtyId: null,
      managerId: 8,
      noManager: false,
    });
    request.flush(rehired);
    http.expectOne('/api/workers/rehires').flush([{ ...candidate, pendingPeriodId: 21 }]);
    fixture.detectChanges();
    expect(page.message()).toContain('IT now records the account decision');
    expect(element.textContent).toContain('Rehire #21');
    expect(element.textContent).toContain('Waiting for IT');
    expect(element.textContent).toContain('IT review required');
    expect(element.textContent).toContain('No access template matches');
    // HR never sees the account decision form, and the rehire form closes once the worker is pending.
    expect(element.querySelector('#decision-reason')).toBeNull();
    expect(element.querySelector('#rehire-start')).toBeNull();
  });

  it('lets IT record reuse of an unretired own account with a reason', () => {
    const { fixture, page, http } = setup('it');
    http.expectOne('/api/workers/rehires').flush([{ ...candidate, pendingPeriodId: 21 }]);
    page.open(7);
    http.expectOne('/api/workers/7/history').flush(rehired);
    http.expectNone('/api/onboarding/lookups');
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    expect(element.querySelector('h1')?.textContent).toContain('Rehire account decisions');
    expect(element.querySelector('#rehire-start')).toBeNull();
    expect(page.reusable(rehired).map((account) => account.id)).toEqual([11]);

    page.decide();
    expect(page.message()).toBe('Choose Reuse or Replace.');
    page.choose('decision', 'Reuse');
    page.decide();
    expect(page.message()).toBe('Choose the account to reuse.');
    page.choose('accountId', '11');
    page.decide();
    expect(page.message()).toBe('A reason is required.');
    page.choose('reason', '  Returning within a year  ');
    page.decide();
    const request = http.expectOne('/api/workers/periods/21/account-decision');
    expect(request.request.body).toEqual({
      decision: 'Reuse',
      accountId: 11,
      reason: 'Returning within a year',
    });
    const decided = rehired.periods[1];
    request.flush({
      ...rehired,
      pendingPeriodId: null,
      periods: [
        firstPeriod,
        {
          ...decided,
          accountId: 11,
          accountDecision: 'Reuse',
          accountDecisionByUPN: 'AppUser:2',
          accountDecisionReason: 'Returning within a year',
        },
      ],
    });
    http.expectOne('/api/workers/rehires').flush([]);
    fixture.detectChanges();
    expect(page.message()).toBe('Reuse recorded for sreturn.');
    expect(element.textContent).toContain('Reuse by AppUser:2');
    expect(element.textContent).toContain('Returning within a year');
    expect(element.querySelector('#decision-reason')).toBeNull();
  });

  it('drives every control through the page and reports API errors', () => {
    const { fixture, page, http } = setup('hr');
    http.expectOne('/api/workers/rehires').flush([candidate]);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    const input = (selector: string, value: string, event = 'input') => {
      const control = element.querySelector<HTMLInputElement | HTMLSelectElement>(selector)!;
      control.value = value;
      control.dispatchEvent(new Event(event));
    };

    input('#rehire-search', ' sret ');
    (element.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    http.expectOne('/api/workers/rehires?search=sret').flush([candidate]);
    fixture.detectChanges();
    (element.querySelector('tbody button') as HTMLButtonElement).click();
    http.expectOne('/api/workers/7/history').flush(history);
    http.expectOne('/api/onboarding/lookups').flush(lookups);
    fixture.detectChanges();

    input('#rehire-type', 'Student', 'change');
    input('#rehire-start', '2027-02-01');
    input('#rehire-end', '2027-06-30');
    input('#rehire-departmentId', '2', 'change');
    input('#rehire-locationId', '1', 'change');
    input('#rehire-jobTitleId', '3', 'change');
    input('#rehire-specialtyId', '4', 'change');
    input('#rehire-manager-search', 'Lead');
    (element.querySelector('#rehire-manager-search + button') as HTMLButtonElement).click();
    http.expectOne('/api/employees?search=Lead&pageSize=25').flush({ items: [] });
    input('#rehire-manager', '', 'change');
    const checkbox = element.querySelector<HTMLInputElement>('input[type="checkbox"]')!;
    checkbox.checked = true;
    checkbox.dispatchEvent(new Event('change'));
    (element.querySelectorAll('form')[1] as HTMLFormElement).dispatchEvent(new Event('submit'));
    const request = http.expectOne('/api/workers/7/rehire');
    expect(request.request.body).toMatchObject({
      employmentType: 'Student',
      endDate: '2027-06-30',
      specialtyId: 4,
      noManager: true,
    });
    request.flush(
      { title: 'Only offboarded or disabled workers can be rehired' },
      { status: 409, statusText: 'Conflict' },
    );
    expect(page.message()).toBe('Only offboarded or disabled workers can be rehired');

    page.rehire();
    http
      .expectOne('/api/workers/7/rehire')
      .flush({ detail: 'Start date is required.' }, { status: 400, statusText: 'Bad' });
    expect(page.message()).toBe('Start date is required.');
    page.rehire();
    http.expectOne('/api/workers/7/rehire').flush({}, { status: 400, statusText: 'Bad' });
    expect(page.message()).toBe('Check the rehire details.');
    page.rehire();
    http.expectOne('/api/workers/7/rehire').flush({}, { status: 409, statusText: 'Conflict' });
    expect(page.message()).toBe('This worker changed. Reload and try again.');
    page.open(8);
    http.expectOne('/api/workers/8/history').flush({}, { status: 404, statusText: 'Missing' });
    http.expectOne('/api/onboarding/lookups').flush({}, { status: 403, statusText: 'Forbidden' });
    expect(page.message()).toBe('Rehire unavailable. Check your permissions and connection.');
    page.findManagers();
    http
      .expectOne('/api/employees?search=&pageSize=25')
      .flush({}, { status: 404, statusText: 'Missing' });
    expect(page.message()).toBe('That worker or period no longer exists. Reload the list.');
    page.search();
    http
      .expectOne('/api/workers/rehires?search=sret')
      .flush({}, { status: 500, statusText: 'Error' });
    expect(page.message()).toBe('Rehire unavailable. Check your permissions and connection.');
  });

  it('clears the previous worker and actions when another history cannot load', () => {
    const { fixture, page, http } = setup('it');
    http.expectOne('/api/workers/rehires').flush([{ ...candidate, pendingPeriodId: 21 }]);
    page.open(7);
    http.expectOne('/api/workers/7/history').flush(rehired);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    expect(element.querySelector('#decision-reason')).not.toBeNull();

    page.open(8);
    fixture.detectChanges();
    expect(page.history()).toBeNull();
    expect(element.querySelector('#decision-reason')).toBeNull();
    http.expectOne('/api/workers/8/history').flush({}, { status: 404, statusText: 'Missing' });
    fixture.detectChanges();
    expect(page.history()).toBeNull();
    expect(element.querySelector('#decision-reason')).toBeNull();
    expect(page.message()).toContain('no longer exists');
  });

  it('drives the IT decision form through the page', () => {
    const { fixture, page, http } = setup('it');
    http.expectOne('/api/workers/rehires').flush([{ ...candidate, pendingPeriodId: 21 }]);
    page.open(7);
    http.expectOne('/api/workers/7/history').flush(rehired);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    const radio = (value: string) => {
      const control = element.querySelector<HTMLInputElement>(
        `input[type="radio"][value="${value}"]`,
      )!;
      control.checked = true;
      control.dispatchEvent(new Event('change'));
      fixture.detectChanges();
    };
    radio('Reuse');
    const account = element.querySelector<HTMLSelectElement>('#decision-account')!;
    account.value = '11';
    account.dispatchEvent(new Event('change'));
    radio('Replace');
    expect(element.querySelector('#decision-account')).toBeNull();
    const reason = element.querySelector<HTMLTextAreaElement>('#decision-reason')!;
    reason.value = 'Former account was compromised';
    reason.dispatchEvent(new Event('input'));
    (element.querySelectorAll('form')[1] as HTMLFormElement).dispatchEvent(new Event('submit'));
    const request = http.expectOne('/api/workers/periods/21/account-decision');
    expect(request.request.body).toEqual({
      decision: 'Replace',
      accountId: null,
      reason: 'Former account was compromised',
    });
    request.flush(
      { title: 'IT already recorded the account decision for this period' },
      { status: 409, statusText: 'Conflict' },
    );
    expect(page.message()).toBe('IT already recorded the account decision for this period');

    page.history.set({ ...rehired, pendingPeriodId: null });
    page.decide();
    http.expectNone('/api/workers/periods/21/account-decision');
    page.history.set(null);
    page.rehire();
    http.verify();
  });
});
