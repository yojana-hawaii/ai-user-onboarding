import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { describe, expect, it } from 'vitest';
import { Approvals, PendingApproval } from './approvals';

function setup() {
  TestBed.configureTestingModule({
    imports: [Approvals],
    providers: [provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(Approvals);
  return { fixture, page: fixture.componentInstance, http: TestBed.inject(HttpTestingController) };
}

// ICU may separate the time and AM/PM with a narrow no-break space.
const plain = (text: string) => text.replace(/\s/g, ' ');

function approval(id: number, change: Partial<PendingApproval> = {}): PendingApproval {
  return {
    id,
    requestId: 100 + id,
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
        legalLastName: `Doe${id}`,
        preferredName: null,
        employmentType: 'Contractor',
        startDate: '2030-03-10',
        requestedEndAt: '2030-06-30T03:00:00Z',
      },
      assignments: {
        departments: [{ id: 1, name: 'Synthetic medical', isPrimary: true }],
        locations: [
          { id: 1, name: 'Synthetic clinic', isPrimary: false },
          { id: 2, name: 'Synthetic annex', isPrimary: true },
        ],
        jobTitles: [{ id: 1, name: 'Synthetic nurse', isPrimary: true }],
        specialties: [],
      },
      access: {
        templates: [{ id: 1, name: 'All staff', version: 2, matchedOn: 'All employees' }],
        groups: [{ groupType: 'AD_Security', groupName: 'Synthetic staff', isRequired: true }],
        m365LicenseSku: 'O365_BUSINESS_PREMIUM',
        licenseRequiresReview: false,
        ehrAccessRequired: true,
      },
    },
    ...change,
  };
}

describe('Approvals', () => {
  it('shows each pending revision with the access it grants', () => {
    const { fixture, http } = setup();
    http
      .expectOne('/api/approvals')
      .flush([
        approval(1),
        approval(2, { actingAs: 'Delegate', isUrgent: true, escalationLevel: 1, expiresAt: null }),
      ]);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    const cards = element.querySelectorAll('article');
    expect(cards.length).toBe(2);
    const first = plain(cards[0].textContent ?? '');
    expect(first).toContain('Onboarding: Jane Doe1 (revision 1)');
    expect(first).toContain('Synthetic medical, Synthetic annex, Synthetic nurse');
    expect(first).toContain('All staff (version 2): All employees');
    expect(first).toContain('AD_Security: Synthetic staff');
    expect(first).toContain('O365_BUSINESS_PREMIUM');
    expect(first).toContain('Required');
    expect(first).toContain('Jun 29, 2030, 5:00 PM HST');
    expect(first).toContain('Ordinary, level 0, acting as manager');
    expect(first).toContain('escalates Mar 4, 2030, 8:00 AM HST');
    const second = plain(cards[1].textContent ?? '');
    expect(second).toContain('Urgent, level 1, acting as delegate');
    expect(second).not.toContain('escalates');
  });

  it('posts an approval with the trimmed comment and removes the card', () => {
    const { fixture, page, http } = setup();
    http.expectOne('/api/approvals').flush([approval(1), approval(2)]);
    page.comment(1, '  Start date confirmed  ');
    page.decide(page.pending()[0], 'Approved');
    const request = http.expectOne('/api/approvals/1/decision');
    expect(request.request.method).toBe('POST');
    expect(request.request.body).toEqual({
      decision: 'Approved',
      comments: 'Start date confirmed',
    });
    request.flush({});
    fixture.detectChanges();
    expect(page.pending().map((row) => row.id)).toEqual([2]);
    expect(page.comments()).toEqual({});
    expect(page.message()).toBe('Jane Doe1 approved.');
  });

  it('posts a rejection without a blank comment', () => {
    const { page, http } = setup();
    http.expectOne('/api/approvals').flush([approval(1)]);
    page.comment(1, '   ');
    page.decide(page.pending()[0], 'Rejected');
    const request = http.expectOne('/api/approvals/1/decision');
    expect(request.request.body).toEqual({ decision: 'Rejected', comments: null });
    request.flush({});
    expect(page.pending()).toEqual([]);
    expect(page.message()).toBe('Jane Doe1 rejected.');
  });

  it('shows an empty state once loaded', () => {
    const { fixture, http } = setup();
    http.expectOne('/api/approvals').flush([]);
    fixture.detectChanges();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain(
      'No approvals are waiting for you.',
    );
  });

  it('refreshes the list when an approval moved or is no longer theirs', () => {
    const { page, http } = setup();
    http.expectOne('/api/approvals').flush([approval(1), approval(2)]);
    page.decide(page.pending()[0], 'Approved');
    http
      .expectOne('/api/approvals/1/decision')
      .flush(
        { title: 'This approval moved to another approver' },
        { status: 409, statusText: 'Conflict' },
      );
    http.expectOne('/api/approvals').flush([approval(2)]);
    expect(page.pending().map((row) => row.id)).toEqual([2]);
    expect(page.message()).toBe('This approval moved to another approver. The list was refreshed.');

    page.decide(page.pending()[0], 'Approved');
    http.expectOne('/api/approvals/2/decision').flush({}, { status: 403, statusText: 'Forbidden' });
    http.expectOne('/api/approvals').flush([]);
    expect(page.message()).toBe('You can no longer decide that approval. The list was refreshed.');
  });

  it('reports invalid comments and unavailable service', () => {
    const { page, http } = setup();
    http.expectOne('/api/approvals').flush([approval(1)]);
    page.decide(page.pending()[0], 'Approved');
    http
      .expectOne('/api/approvals/1/decision')
      .flush({ detail: 'Comments too long.' }, { status: 400, statusText: 'Bad Request' });
    expect(page.message()).toBe('Comments too long.');
    expect(page.busy()).toBe(false);
    page.decide(page.pending()[0], 'Approved');
    http
      .expectOne('/api/approvals/1/decision')
      .flush({}, { status: 500, statusText: 'Server Error' });
    expect(page.message()).toBe('Approvals unavailable. Check your permissions and connection.');
  });

  it('reports a failed initial load', () => {
    const { page, http } = setup();
    http.expectOne('/api/approvals').flush({}, { status: 500, statusText: 'Server Error' });
    expect(page.loaded()).toBe(true);
    expect(page.message()).toBe('Approvals unavailable. Check your permissions and connection.');
  });
});
