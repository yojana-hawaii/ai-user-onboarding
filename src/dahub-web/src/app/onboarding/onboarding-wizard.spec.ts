import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { describe, expect, it } from 'vitest';
import { Lookups, OnboardingWizard, ResolvedAccess } from './onboarding-wizard';

function setup() {
  TestBed.configureTestingModule({
    imports: [OnboardingWizard],
    providers: [provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(OnboardingWizard);
  fixture.detectChanges();
  return {
    fixture,
    page: fixture.componentInstance,
    http: TestBed.inject(HttpTestingController),
    element: fixture.nativeElement as HTMLElement,
  };
}

const lookups: Lookups = {
  departments: [
    { id: 1, label: 'Synthetic medical' },
    { id: 2, label: 'Synthetic dental' },
  ],
  locations: [
    { id: 1, label: 'Synthetic clinic' },
    { id: 2, label: 'Synthetic annex' },
  ],
  jobTitles: [{ id: 1, label: 'Synthetic nurse' }],
  specialties: [{ id: 1, label: 'Synthetic pediatrics' }],
};
const access: ResolvedAccess = {
  templates: [
    {
      id: 1,
      name: 'All staff',
      version: 1,
      matchedOn: 'All employees (no criteria)',
      groups: [
        {
          groupType: 'AD_Security',
          groupName: 'Synthetic staff',
          groupIdentifier: 'CN=Staff,DC=example,DC=test',
          isRequired: true,
        },
      ],
    },
    {
      id: 2,
      name: 'Medical nurses',
      version: 3,
      matchedOn: 'Department: Synthetic medical, JobTitle: Synthetic nurse',
      groups: [],
    },
  ],
  m365LicenseSku: 'O365_BUSINESS_PREMIUM',
  licenseRequiresReview: false,
  ehrAccessRequired: true,
};

type Setup = ReturnType<typeof setup>;

function fillDetails({ page, http }: Setup) {
  page.first.set('Jane');
  page.last.set('Doe');
  page.previewUsername();
  http
    .expectOne('/api/employees/preview-username?firstName=Jane&lastName=Doe')
    .flush({ username: 'jdoe' });
  page.start.set('2027-01-11');
  page.searchManagers('Synthetic');
  http.expectOne('/api/employees?search=Synthetic&status=Active&pageSize=25').flush({
    items: [
      {
        id: 10,
        legalFirstName: 'Synthetic',
        legalLastName: 'Manager',
        preferredName: null,
        username: 'smanager',
      },
    ],
  });
  page.managerId.set(10);
}

function chooseProfile(context: Setup) {
  const { page, http } = context;
  page.next();
  http.expectOne('/api/onboarding/lookups').flush(lookups);
  page.toggle('departments', 1, true);
  page.toggle('locations', 1, true);
  page.toggle('locations', 2, true);
  page.setPrimary('locations', 2);
  page.toggle('jobTitles', 1, true);
}

describe('Onboarding wizard', () => {
  it('step 1 blocks Next until required details are valid and shows the username preview', () => {
    const context = setup();
    const { page, http, fixture, element } = context;
    page.next();
    expect(page.message()).toBe('Legal first and last names are required.');
    expect(page.step()).toBe(1);

    page.first.set('Jane');
    page.previewUsername();
    // No request until both names are present.
    http.expectNone((request) => request.url === '/api/employees/preview-username');
    page.last.set('Doe');
    page.previewUsername();
    http
      .expectOne('/api/employees/preview-username?firstName=Jane&lastName=Doe')
      .flush({ username: 'jdoe' });
    fixture.detectChanges();
    expect((element.querySelector('#onb-username') as HTMLInputElement).value).toBe('jdoe');
    expect((element.querySelector('#onb-username') as HTMLInputElement).readOnly).toBe(true);

    // A newer name replaces the suggestion, and an unusable name clears it.
    page.last.set('Doer');
    page.previewUsername();
    http
      .expectOne('/api/employees/preview-username?firstName=Jane&lastName=Doer')
      .flush({}, { status: 400, statusText: 'Bad Request' });
    expect(page.username()).toBe('');

    page.next();
    expect(page.message()).toBe('A start date is required.');
    page.start.set('2027-01-11');
    page.end.set('2020-01-01T08:00');
    page.next();
    expect(page.message()).toBe('The end time must be in the future.');
    page.end.set('2027-01-10T23:00');
    page.next();
    // The datetime is in the future but still before the start date.
    expect(page.message()).toBe(
      new Date('2027-01-11T09:00:00Z') <= new Date()
        ? 'The end time must be in the future.'
        : 'The end time cannot be before the start date.',
    );
    page.end.set('');
    page.next();
    expect(page.message()).toBe('Select a manager or confirm that the worker has none.');
    page.noManager.set(true);
    page.next();
    expect(page.step()).toBe(2);
    http.expectOne('/api/onboarding/lookups').flush(lookups);
    http.verify();
  });

  it('manager search asks only for active employees and keeps the latest result', () => {
    const { page, http, fixture, element } = setup();
    page.searchManagers('Syn');
    const stale = http.expectOne('/api/employees?search=Syn&status=Active&pageSize=25');
    page.searchManagers('Synthetic');
    expect(stale.cancelled).toBe(true);
    http.expectOne('/api/employees?search=Synthetic&status=Active&pageSize=25').flush({
      items: [
        {
          id: 10,
          legalFirstName: 'Synthetic',
          legalLastName: 'Manager',
          preferredName: null,
          username: 'smanager',
        },
      ],
    });
    fixture.detectChanges();
    expect(element.querySelector('#onb-manager')?.textContent).toContain(
      'Synthetic Manager (smanager)',
    );
    page.searchManagers('');
    expect(page.managers()).toEqual([]);
    http.verify();
  });

  it('step 2 requires department, location and job title and reloads active choices', () => {
    const context = setup();
    const { page, http, fixture, element } = context;
    fillDetails(context);
    page.next();
    http.expectOne('/api/onboarding/lookups').flush(lookups);
    fixture.detectChanges();
    expect(element.querySelector('h2')?.textContent).toContain('Step 2');
    expect(element.textContent).toContain('Synthetic pediatrics');

    page.next();
    expect(page.message()).toBe('Choose at least one department.');
    page.toggle('departments', 1, true);
    page.toggle('departments', 2, true);
    // The first choice is primary until another is picked.
    expect(page.selection().departments).toEqual({ ids: [1, 2], primary: 1 });
    page.setPrimary('departments', 2);
    page.toggle('departments', 2, false);
    expect(page.selection().departments).toEqual({ ids: [1], primary: 1 });
    page.next();
    expect(page.message()).toBe('Choose at least one location.');
    page.toggle('locations', 2, true);
    page.next();
    expect(page.message()).toBe('Choose at least one job title.');
    page.toggle('jobTitles', 1, true);
    page.toggle('specialties', 1, true);
    fixture.detectChanges();
    expect(element.querySelectorAll('input[type=radio]').length).toBe(4);

    // Going back and returning reloads choices; a deactivated location drops out.
    page.back();
    page.next();
    http.expectOne('/api/onboarding/lookups').flush({
      ...lookups,
      locations: [{ id: 1, label: 'Synthetic clinic' }],
    });
    expect(page.selection().locations).toEqual({ ids: [], primary: null });
    page.next();
    expect(page.message()).toBe('Choose at least one location.');
    http.verify();
  });

  it('step 3 shows each matched template with its reason and groups, then submits', () => {
    const context = setup();
    const { page, http, fixture, element } = context;
    fillDetails(context);
    page.preferred.set(' JD ');
    page.end.set('2027-06-30T17:00');
    chooseProfile(context);
    page.next();
    const preview = http.expectOne('/api/onboarding/preview');
    expect(preview.request.body).toEqual({
      departments: [{ id: 1, isPrimary: true }],
      locations: [
        { id: 1, isPrimary: false },
        { id: 2, isPrimary: true },
      ],
      jobTitles: [{ id: 1, isPrimary: true }],
      specialties: [],
    });
    preview.flush(access);
    fixture.detectChanges();
    const cards = Array.from(element.querySelectorAll('article'));
    expect(cards.map((card) => card.querySelector('h3')?.textContent?.trim())).toEqual([
      'All staff (version 1)',
      'Medical nurses (version 3)',
    ]);
    expect(cards[0].textContent).toContain('Matched on: All employees (no criteria)');
    expect(cards[0].textContent).toContain('AD_Security: Synthetic staff');
    expect(cards[1].textContent).toContain(
      'Department: Synthetic medical, JobTitle: Synthetic nurse',
    );
    expect(cards[1].textContent).toContain('No groups');
    expect(element.textContent).toContain('O365_BUSINESS_PREMIUM');
    expect(element.textContent).toContain('EHR access is required');

    page.submit();
    const submit = http.expectOne('/api/onboarding/requests');
    expect(submit.request.method).toBe('POST');
    expect(submit.request.body).toMatchObject({
      legalFirstName: 'Jane',
      legalLastName: 'Doe',
      preferredName: 'JD',
      employmentType: 'FT',
      startDate: '2027-01-11',
      endAt: '2027-07-01T03:00:00.000Z',
      managerId: 10,
      noManager: false,
      reviewedTemplates: [
        { id: 1, version: 1 },
        { id: 2, version: 3 },
      ],
    });
    submit.flush({ requestId: 41, username: 'jdoe', email: 'jdoe@example.test' });
    fixture.detectChanges();
    expect(element.textContent).toContain(
      'Request 41 for jdoe (jdoe@example.test) is waiting for manager approval',
    );

    page.restart();
    expect(page.step()).toBe(1);
    expect(page.first()).toBe('');
    expect(page.selection().departments.ids).toEqual([]);
    http.verify();
  });

  it('shows an empty match list and re-previews when access changed before submission', () => {
    const context = setup();
    const { page, http, fixture, element } = context;
    fillDetails(context);
    chooseProfile(context);
    page.next();
    http
      .expectOne('/api/onboarding/preview')
      .flush({ ...access, templates: [], m365LicenseSku: null, ehrAccessRequired: false });
    fixture.detectChanges();
    expect(element.textContent).toContain('No access templates match this profile.');
    expect(element.textContent).toContain('Microsoft 365 license: None');

    page.submit();
    http
      .expectOne('/api/onboarding/requests')
      .flush(
        { type: 'urn:dahub:onboarding:access-changed' },
        { status: 409, statusText: 'Conflict' },
      );
    http.expectOne('/api/onboarding/preview').flush(access);
    expect(page.access()?.templates.length).toBe(2);
    expect(page.message()).toBe(
      'Matched access changed since your review. Check the updated preview.',
    );

    page.submit();
    http
      .expectOne('/api/onboarding/requests')
      .flush(
        { detail: 'Choose an active department.' },
        { status: 400, statusText: 'Bad Request' },
      );
    expect(page.message()).toBe('Choose an active department.');
    for (const [status, text] of [
      [409, 'Another change conflicted with this request. Review it and submit again.'],
      [503, 'New-hire submission is not configured yet. Contact IT.'],
      [403, 'Onboarding unavailable. Check your permissions and connection.'],
    ] as const) {
      page.submit();
      http.expectOne('/api/onboarding/requests').flush({}, { status, statusText: 'Error' });
      expect(page.message()).toBe(text);
    }

    page.back();
    expect(page.step()).toBe(2);
    http.expectOne('/api/onboarding/lookups').flush(lookups);
    expect(page.selection().locations.primary).toBe(2);
    http.verify();
  });

  it('reports lookup and preview failures', () => {
    const context = setup();
    const { page, http } = context;
    fillDetails(context);
    page.next();
    http.expectOne('/api/onboarding/lookups').flush({}, { status: 403, statusText: 'Forbidden' });
    expect(page.message()).toBe('Onboarding unavailable. Check your permissions and connection.');
    page.toggle('departments', 1, true);
    page.toggle('locations', 1, true);
    page.toggle('jobTitles', 1, true);
    page.next();
    http
      .expectOne('/api/onboarding/preview')
      .flush({ detail: 'Choose an active job title.' }, { status: 400, statusText: 'Bad Request' });
    expect(page.message()).toBe('Choose an active job title.');
    expect(page.busy()).toBe(false);
    http.verify();
  });
});
