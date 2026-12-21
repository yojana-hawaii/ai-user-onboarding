import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ActivatedRoute } from '@angular/router';
import { describe, expect, it } from 'vitest';
import { Delegation, DelegationView, fromHonolulu, honoluluTime } from './delegation';

function setup(mode: 'own' | 'backup') {
  TestBed.configureTestingModule({
    imports: [Delegation],
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      { provide: ActivatedRoute, useValue: { snapshot: { data: { mode } } } },
    ],
  });
  const fixture = TestBed.createComponent(Delegation);
  return { fixture, page: fixture.componentInstance, http: TestBed.inject(HttpTestingController) };
}

// ICU may separate the time and AM/PM with a narrow no-break space.
const plain = (text: string) => text.replace(/\s/g, ' ');

const row: DelegationView = {
  id: 9,
  delegateUserId: 2,
  delegateName: 'Synthetic delegate',
  assignedByUPN: 'AppUser:1',
  startsAt: '2030-03-01T18:00:00Z',
  endsAt: '2030-03-03T18:00:00Z',
  createdAt: '2030-02-28T00:00:00Z',
  revokedAt: null,
  revokedByUPN: null,
  status: 'Scheduled',
};

describe('Honolulu time', () => {
  it('converts entered wall-clock time to UTC and displays UTC in Honolulu time', () => {
    expect(fromHonolulu('2030-03-01T08:00')).toBe('2030-03-01T18:00:00.000Z');
    expect(plain(honoluluTime('2030-03-01T18:00:00Z'))).toBe('Mar 1, 2030, 8:00 AM HST');
  });
});

describe('Delegation', () => {
  it('lets a manager assign and revoke their own delegate in Honolulu time', () => {
    const { fixture, page, http } = setup('own');
    http
      .expectOne('/api/delegations')
      .flush({ managerEmployeeId: 200, managerName: 'Synthetic Alpha', delegations: [row] });
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    expect(element.querySelector('h1')?.textContent).toContain('Approval delegation');
    expect(element.textContent).toContain('Delegations for Synthetic Alpha');
    expect(plain(element.textContent ?? '')).toContain('Mar 1, 2030, 8:00 AM HST');
    expect(element.querySelector('#manager-search')).toBeNull();

    page.findDelegates();
    http
      .expectOne((request) => request.url === '/api/delegations/delegates')
      .flush([{ id: 2, displayName: 'Synthetic delegate' }]);
    page.assign();
    expect(page.message()).toBe('Choose a delegate and both start and end times.');
    page.delegateId.set('2');
    page.startsAt.set('2030-04-01T08:00');
    page.endsAt.set('2030-04-01T08:00');
    page.assign();
    expect(page.message()).toBe('The end must be after the start.');
    page.endsAt.set('2030-04-02T17:00');
    page.assign();
    const post = http.expectOne('/api/delegations');
    expect(post.request.method).toBe('POST');
    expect(post.request.body).toEqual({
      managerEmployeeId: 200,
      delegateUserId: 2,
      startsAt: '2030-04-01T18:00:00.000Z',
      endsAt: '2030-04-03T03:00:00.000Z',
    });
    post.flush({ id: 10 });
    http
      .expectOne((request) => request.params.get('managerId') === '200')
      .flush({ managerEmployeeId: 200, managerName: 'Synthetic Alpha', delegations: [row] });
    expect(page.message()).toBe('Delegate assigned.');

    page.revoke(row);
    http.expectOne('/api/delegations/9/revoke').flush({ id: 9 });
    http
      .expectOne((request) => request.params.get('managerId') === '200')
      .flush({
        managerEmployeeId: 200,
        managerName: 'Synthetic Alpha',
        delegations: [
          { ...row, status: 'Revoked', revokedAt: row.createdAt, revokedByUPN: 'AppUser:1' },
        ],
      });
    fixture.detectChanges();
    expect(page.message()).toBe('Delegation to Synthetic delegate revoked.');
    expect(element.textContent).toContain('by AppUser:1');
    expect(element.querySelector('tbody button')).toBeNull();
  });

  it('lets HR or Admin pick a manager and reports API errors', () => {
    const { fixture, page, http } = setup('backup');
    http.expectNone('/api/delegations');
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    expect(element.querySelector('h1')?.textContent).toContain('Delegation backup');
    page.assign();
    page.findDelegates();
    http.expectNone((request) => request.url === '/api/delegations/delegates');

    page.managerTerm.set('alpha');
    page.findManagers();
    http
      .expectOne((request) => request.params.get('search') === 'alpha')
      .flush([{ id: 200, name: 'Synthetic Alpha', username: 'salpha' }]);
    fixture.detectChanges();
    expect(element.textContent).toContain('Synthetic Alpha (salpha)');
    page.chooseManager('');
    page.chooseManager('200');
    http
      .expectOne((request) => request.params.get('managerId') === '200')
      .flush({ managerEmployeeId: 200, managerName: 'Synthetic Alpha', delegations: [] });
    fixture.detectChanges();
    expect(element.textContent).toContain('No delegations yet.');

    page.delegateId.set('2');
    page.startsAt.set('2030-04-01T08:00');
    page.endsAt.set('2030-04-02T08:00');
    const failures: [number, object | null, string][] = [
      [400, { detail: 'The start cannot be in the past.' }, 'The start cannot be in the past.'],
      [400, null, 'Check the delegation details.'],
      [
        409,
        { title: 'This manager already has a delegation in that period' },
        'This manager already has a delegation in that period',
      ],
      [409, null, 'This delegation changed. Reload and try again.'],
      [404, null, 'That manager or delegation no longer exists.'],
      [403, null, 'You can manage only your own delegations.'],
      [500, null, 'Delegation unavailable. Check your permissions and connection.'],
    ];
    for (const [status, body, message] of failures) {
      page.assign();
      http.expectOne('/api/delegations').flush(body, { status, statusText: 'Error' });
      expect(page.message()).toBe(message);
      expect(page.busy()).toBe(false);
    }

    page.findManagers();
    http
      .expectOne((request) => request.url === '/api/delegations/managers')
      .flush(null, { status: 403, statusText: 'Forbidden' });
    page.findDelegates();
    http
      .expectOne((request) => request.url === '/api/delegations/delegates')
      .flush(null, { status: 500, statusText: 'Error' });
    page.revoke(row);
    http
      .expectOne('/api/delegations/9/revoke')
      .flush(null, { status: 409, statusText: 'Conflict' });
    expect(page.message()).toBe('This delegation changed. Reload and try again.');
    http.verify();
  });

  it('reads every form control through the page', () => {
    const { fixture, page, http } = setup('backup');
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    const type = (selector: string, value: string, event = 'input') => {
      const control = element.querySelector<HTMLInputElement | HTMLSelectElement>(selector)!;
      control.value = value;
      control.dispatchEvent(new Event(event));
    };
    type('#manager-search', 'alpha');
    (element.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    http
      .expectOne((request) => request.url === '/api/delegations/managers')
      .flush([{ id: 200, name: 'Synthetic Alpha', username: 'salpha' }]);
    fixture.detectChanges();
    type('#manager-select', '200', 'change');
    http
      .expectOne((request) => request.params.get('managerId') === '200')
      .flush({ managerEmployeeId: 200, managerName: 'Synthetic Alpha', delegations: [row] });
    fixture.detectChanges();

    type('#delegate-search', 'synthetic');
    (element.querySelector('#delegate-search + button') as HTMLButtonElement).click();
    http
      .expectOne((request) => request.params.get('search') === 'synthetic')
      .flush([{ id: 2, displayName: 'Synthetic delegate' }]);
    fixture.detectChanges();
    type('#delegate-select', '2', 'change');
    type('#delegate-start', '2030-04-01T08:00');
    type('#delegate-end', '2030-04-02T08:00');
    expect([page.managerTerm(), page.delegateId(), page.startsAt(), page.endsAt()]).toEqual([
      'alpha',
      '2',
      '2030-04-01T08:00',
      '2030-04-02T08:00',
    ]);
    (element.querySelectorAll('form')[1] as HTMLFormElement).dispatchEvent(new Event('submit'));
    const post = http.expectOne('/api/delegations');
    expect(post.request.method).toBe('POST');
    post.flush({ id: 10 });
    http
      .expectOne((request) => request.params.get('managerId') === '200')
      .flush({ managerEmployeeId: 200, managerName: 'Synthetic Alpha', delegations: [row] });
    fixture.detectChanges();

    (element.querySelector('tbody button') as HTMLButtonElement).click();
    expect(http.expectOne('/api/delegations/9/revoke').request.method).toBe('POST');
  });
});
