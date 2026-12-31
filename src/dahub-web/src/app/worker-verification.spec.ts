import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { describe, expect, it } from 'vitest';
import { PendingWorker, WorkerVerification } from './worker-verification';

function setup() {
  TestBed.configureTestingModule({
    imports: [WorkerVerification],
    providers: [provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(WorkerVerification);
  return { fixture, page: fixture.componentInstance, http: TestBed.inject(HttpTestingController) };
}

const worker: PendingWorker = {
  id: 7,
  legalFirstName: 'Synthetic',
  legalLastName: 'Worker',
  preferredName: null,
  username: 'sworker',
  email: 'sworker@example.test',
  employmentType: 'FT',
  managerId: null,
  startDate: null,
  endDate: null,
  importedAt: '2026-12-18T00:00:00Z',
};
const lookups = {
  locations: [{ id: 1, label: 'Synthetic clinic' }],
  departments: [{ id: 2, label: 'Synthetic medical' }],
  jobTitles: [{ id: 3, label: 'Synthetic nurse' }],
  specialties: [{ id: 4, label: 'Synthetic pediatrics' }],
};

describe('Worker verification', () => {
  it('confirms identity, manager, dates and primary assignments', () => {
    const { fixture, page, http } = setup();
    http.expectOne('/api/workers/pending').flush([worker]);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    expect(element.textContent).toContain('sworker@example.test');

    page.open(worker);
    http.expectOne('/api/onboarding/lookups').flush(lookups);
    fixture.detectChanges();
    expect(element.querySelector('h2')?.textContent).toContain('Verify sworker');
    expect(element.textContent).toContain('Synthetic pediatrics');

    page.verify();
    expect(page.message()).toBe('Legal names and start date are required.');
    page.set('startDate', '2019-03-04');
    page.verify();
    expect(page.message()).toBe('Choose a primary department, location and job title.');
    page.set('departmentId', '2');
    page.set('locationId', '1');
    page.set('jobTitleId', '3');
    page.verify();
    expect(page.message()).toBe('Select a manager or confirm that the worker has none.');

    page.managerTerm.set(' Lead ');
    page.findManagers();
    http.expectOne('/api/employees?search=Lead&pageSize=25').flush({
      items: [
        { id: 7, legalFirstName: 'Synthetic', legalLastName: 'Worker', username: 'sworker' },
        { id: 8, legalFirstName: 'Synthetic', legalLastName: 'Lead', username: 'slead' },
      ],
    });
    expect(page.managers().map((manager) => manager.id)).toEqual([8]);
    page.set('managerId', '8');
    page.set('noManager', true);
    page.verify();
    expect(page.message()).toBe('Select a manager or confirm that the worker has none.');
    page.set('noManager', false);
    page.set('preferredName', '  ');
    fixture.detectChanges();
    page.verify();
    const request = http.expectOne('/api/workers/7/verify');
    expect(request.request.body).toEqual({
      legalFirstName: 'Synthetic',
      legalLastName: 'Worker',
      preferredName: null,
      employmentType: 'FT',
      startDate: '2019-03-04',
      endDate: null,
      departmentId: 2,
      locationId: 1,
      jobTitleId: 3,
      specialtyId: null,
      managerId: 8,
      noManager: false,
    });
    request.flush({ id: 7, verificationStatus: 'Verified' });
    http.expectOne('/api/workers/pending').flush([]);
    expect(page.message()).toBe('sworker is HR-verified.');
    expect(page.current()).toBeNull();
    fixture.detectChanges();
    expect(element.textContent).toContain('No imported workers are waiting for HR verification.');
    http.verify();
  });

  it('accepts a confirmed missing manager and explains failures', () => {
    const { page, http } = setup();
    http.expectOne('/api/workers/pending').flush(null, { status: 403, statusText: 'Forbidden' });
    expect(page.message()).toContain('unavailable');
    page.verify();
    page.open({ ...worker, preferredName: 'Syn', startDate: '2020-01-02', endDate: '2027-01-02' });
    http.expectOne('/api/onboarding/lookups').flush(null, { status: 500, statusText: 'Error' });
    for (const [name, value] of [
      ['departmentId', '2'],
      ['locationId', '1'],
      ['jobTitleId', '3'],
      ['specialtyId', '4'],
    ]) {
      page.set(name, value);
    }
    page.set('noManager', true);
    page.findManagers();
    http
      .expectOne('/api/employees?search=&pageSize=25')
      .flush(null, { status: 404, statusText: 'Missing' });
    expect(page.message()).toContain('no longer exists');

    page.verify();
    const first = http.expectOne('/api/workers/7/verify');
    expect(first.request.body).toMatchObject({
      preferredName: 'Syn',
      specialtyId: 4,
      managerId: null,
      noManager: true,
      endDate: '2027-01-02',
    });
    first.flush(
      { detail: 'End date cannot be before the start date.' },
      { status: 400, statusText: 'Bad' },
    );
    expect(page.message()).toBe('End date cannot be before the start date.');
    page.verify();
    http.expectOne('/api/workers/7/verify').flush(null, { status: 400, statusText: 'Bad' });
    expect(page.message()).toBe('Check the verification details.');
    page.verify();
    http.expectOne('/api/workers/7/verify').flush(null, { status: 409, statusText: 'Conflict' });
    expect(page.message()).toContain('already verified');
    expect(page.busy()).toBe(false);
    http.verify();
  });
});
