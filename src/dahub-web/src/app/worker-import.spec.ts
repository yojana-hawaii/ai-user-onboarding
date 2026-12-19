import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { describe, expect, it } from 'vitest';
import { WorkerCandidate, WorkerImport } from './worker-import';

function setup() {
  TestBed.configureTestingModule({
    imports: [WorkerImport],
    providers: [provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(WorkerImport);
  return { fixture, page: fixture.componentInstance, http: TestBed.inject(HttpTestingController) };
}

const candidate = (overrides: Partial<WorkerCandidate>): WorkerCandidate => ({
  objectGuid: '10000000-0000-0000-0000-000000000001',
  entraObjectId: '20000000-0000-0000-0000-000000000001',
  givenName: 'Synthetic',
  surname: 'Worker',
  username: 'sworker',
  email: 'sworker@example.test',
  employmentType: 'FT',
  enabled: true,
  outcome: 'New',
  reasons: [],
  employeeId: null,
  ...overrides,
});

describe('Worker import', () => {
  it('previews directory accounts and imports only ready ones', () => {
    const { fixture, page, http } = setup();
    http.expectOne('/api/workers/directory').flush([
      candidate({}),
      candidate({
        objectGuid: 'b',
        givenName: null,
        surname: null,
        entraObjectId: null,
        outcome: 'Review',
        reasons: ['person-match', 'unknown-code'],
        employeeId: 4,
      }),
      candidate({ objectGuid: 'c', outcome: 'AlreadyImported', employeeId: 5 }),
    ]);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    expect(element.textContent).toContain('Ready to import');
    expect(element.textContent).toContain(
      'Needs review: An app record already uses this identity, username or email; unknown-code',
    );
    expect(element.textContent).toContain('Already imported');
    expect(element.textContent).toContain('(no name)');
    const boxes = element.querySelectorAll<HTMLInputElement>('tbody input[type=checkbox]');
    expect([...boxes].map((box) => box.disabled)).toEqual([false, true, true]);

    page.toggle('10000000-0000-0000-0000-000000000001', true);
    page.toggle('extra', true);
    page.toggle('extra', false);
    fixture.detectChanges();
    expect(element.textContent).toContain('Import 1 selected');
    page.import();
    const request = http.expectOne('/api/workers/import');
    expect(request.request.body).toEqual({ objectGuids: ['10000000-0000-0000-0000-000000000001'] });
    request.flush([
      { objectGuid: 'a', outcome: 'Created', reasons: [], employeeId: 9 },
      { objectGuid: 'b', outcome: 'Review', reasons: ['email'], employeeId: null },
    ]);
    http.expectOne('/api/workers/directory').flush([]);
    expect(page.message()).toBe(
      'Imported 1 worker for HR verification. 1 not imported; review the results.',
    );
    expect(page.selected().size).toBe(0);
    fixture.detectChanges();
    expect(element.textContent).toContain('No directory accounts found.');
    http.verify();
  });

  it('searches by term and explains failures', () => {
    const { page, http } = setup();
    http
      .expectOne('/api/workers/directory')
      .flush(null, { status: 503, statusText: 'Unavailable' });
    expect(page.message()).toBe('No directory is configured for import.');
    page.term.set('  synth ');
    page.search();
    http
      .expectOne('/api/workers/directory?search=synth')
      .flush(null, { status: 400, statusText: 'Bad' });
    expect(page.message()).toBe('Check the search text or selection.');
    page.search();
    http
      .expectOne('/api/workers/directory?search=synth')
      .flush(null, { status: 403, statusText: 'Forbidden' });
    expect(page.message()).toContain('unavailable');
    page.toggle('a', true);
    page.import();
    http.expectOne('/api/workers/import').flush(null, { status: 409, statusText: 'Conflict' });
    expect(page.message()).toContain('Search again and retry');
    page.import();
    http.expectOne('/api/workers/import').flush([
      { objectGuid: 'a', outcome: 'Created', reasons: [], employeeId: 1 },
      { objectGuid: 'b', outcome: 'Created', reasons: [], employeeId: 2 },
    ]);
    http.expectOne('/api/workers/directory?search=synth').flush([]);
    expect(page.message()).toBe('Imported 2 workers for HR verification.');
    expect(page.busy()).toBe(false);
    http.verify();
  });
});
