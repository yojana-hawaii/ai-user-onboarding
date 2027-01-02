import { Component, inject, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { honoluluTime } from './delegation';

interface NamedAssignment {
  id: number;
  name: string;
  isPrimary: boolean;
}
interface SnapshotGroup {
  groupType: string;
  groupName: string;
  isRequired: boolean;
}
interface SnapshotTemplate {
  id: number;
  name: string;
  version: number;
  matchedOn: string;
}
/** The immutable revision snapshot the approver is deciding. */
export interface ApprovalSnapshot {
  worker: {
    legalFirstName: string;
    legalLastName: string;
    preferredName: string | null;
    employmentType: string;
    startDate: string | null;
    requestedEndAt: string | null;
  };
  assignments: {
    departments: NamedAssignment[];
    locations: NamedAssignment[];
    jobTitles: NamedAssignment[];
    specialties: NamedAssignment[];
  };
  access: {
    templates: SnapshotTemplate[];
    groups: SnapshotGroup[];
    m365LicenseSku: string | null;
    licenseRequiresReview: boolean;
    ehrAccessRequired: boolean;
  };
}
export interface PendingApproval {
  id: number;
  requestId: number;
  revision: number;
  requestType: string;
  isUrgent: boolean;
  escalationLevel: number;
  actingAs: 'Manager' | 'Delegate';
  routedAt: string;
  reminderAt: string | null;
  expiresAt: string | null;
  snapshot: ApprovalSnapshot;
}
type Decision = 'Approved' | 'Rejected';

@Component({
  selector: 'app-approvals',
  styles: `
    article {
      border: 1px solid currentColor;
      border-radius: 0.5rem;
      margin-block: 1rem;
      padding: 1rem;
    }
    textarea {
      display: block;
      width: 100%;
    }
  `,
  template: `
    <section>
      <h1>Approvals</h1>
      <p>
        Requests waiting for your decision as the manager or as a manager's current delegate. Each
        decision applies to the revision shown; times are in Honolulu time.
      </p>
      @for (item of pending(); track item.id) {
        <article [attr.aria-labelledby]="'approval-' + item.id">
          <h2 [id]="'approval-' + item.id">
            {{ item.requestType }}: {{ name(item) }} (revision {{ item.revision }})
          </h2>
          <dl>
            <dt>Worker type</dt>
            <dd>{{ item.snapshot.worker.employmentType }}</dd>
            <dt>Start date</dt>
            <dd>{{ item.snapshot.worker.startDate ?? 'Not set' }}</dd>
            <dt>Requested end</dt>
            <dd>
              {{
                item.snapshot.worker.requestedEndAt
                  ? time(item.snapshot.worker.requestedEndAt)
                  : 'None'
              }}
            </dd>
            <dt>Primary assignments</dt>
            <dd>{{ primaries(item) }}</dd>
            <dt>Templates</dt>
            <dd>
              @for (template of item.snapshot.access.templates; track template.id) {
                <div>
                  {{ template.name }} (version {{ template.version }}): {{ template.matchedOn }}
                </div>
              } @empty {
                No templates matched.
              }
            </dd>
            <dt>Groups</dt>
            <dd>
              @for (group of item.snapshot.access.groups; track $index) {
                <div>{{ group.groupType }}: {{ group.groupName }}</div>
              } @empty {
                No groups.
              }
            </dd>
            <dt>License</dt>
            <dd>
              {{ item.snapshot.access.m365LicenseSku ?? 'None' }}
              @if (item.snapshot.access.licenseRequiresReview) {
                (IT review required)
              }
            </dd>
            <dt>EHR access</dt>
            <dd>{{ item.snapshot.access.ehrAccessRequired ? 'Required' : 'Not required' }}</dd>
            <dt>Routing</dt>
            <dd>
              {{ item.isUrgent ? 'Urgent' : 'Ordinary' }}, level {{ item.escalationLevel }}, acting
              as {{ item.actingAs === 'Delegate' ? 'delegate' : 'manager' }}. Routed
              {{ time(item.routedAt) }}
              @if (item.expiresAt) {
                ; escalates {{ time(item.expiresAt) }}
              }
            </dd>
          </dl>
          <label [for]="'comment-' + item.id">Comment (optional)</label>
          <textarea
            [id]="'comment-' + item.id"
            maxlength="1000"
            rows="3"
            [value]="comments()[item.id] ?? ''"
            (input)="comment(item.id, $any($event.target).value)"
          ></textarea>
          <button type="button" [disabled]="busy()" (click)="decide(item, 'Approved')">
            Approve
          </button>
          <button type="button" [disabled]="busy()" (click)="decide(item, 'Rejected')">
            Reject
          </button>
        </article>
      } @empty {
        @if (loaded()) {
          <p>No approvals are waiting for you.</p>
        }
      }
      <p role="status" aria-live="polite">{{ message() }}</p>
    </section>
  `,
})
export class Approvals {
  private readonly http = inject(HttpClient);
  readonly pending = signal<PendingApproval[]>([]);
  readonly comments = signal<Record<number, string>>({});
  readonly loaded = signal(false);
  readonly busy = signal(false);
  readonly message = signal('');
  readonly time = honoluluTime;

  constructor() {
    this.load();
  }

  name(item: PendingApproval) {
    const worker = item.snapshot.worker;
    return `${worker.preferredName ?? worker.legalFirstName} ${worker.legalLastName}`;
  }

  primaries(item: PendingApproval) {
    const assignments = item.snapshot.assignments;
    return [
      assignments.departments,
      assignments.locations,
      assignments.jobTitles,
      assignments.specialties,
    ]
      .map((rows) => rows.find((row) => row.isPrimary)?.name)
      .filter((name) => name)
      .join(', ');
  }

  comment(id: number, value: string) {
    this.comments.update((current) => ({ ...current, [id]: value }));
  }

  decide(item: PendingApproval, decision: Decision) {
    this.busy.set(true);
    this.message.set(decision === 'Approved' ? 'Approving…' : 'Rejecting…');
    const comments = (this.comments()[item.id] ?? '').trim();
    this.http
      .post(`/api/approvals/${item.id}/decision`, { decision, comments: comments || null })
      .subscribe({
        next: () => {
          this.remove(item.id);
          this.busy.set(false);
          this.message.set(
            `${this.name(item)} ${decision === 'Approved' ? 'approved' : 'rejected'}.`,
          );
        },
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  private remove(id: number) {
    this.pending.update((rows) => rows.filter((row) => row.id !== id));
    this.comments.update((current) => {
      const next = { ...current };
      delete next[id];
      return next;
    });
  }

  private load(message = '') {
    this.http.get<PendingApproval[]>('/api/approvals').subscribe({
      next: (pending) => {
        this.pending.set(pending);
        this.loaded.set(true);
        this.busy.set(false);
        this.message.set(message);
      },
      error: () => {
        // Report only: reloading after a failed load could repeat forever.
        this.loaded.set(true);
        this.busy.set(false);
        this.message.set('Approvals unavailable. Check your permissions and connection.');
      },
    });
  }

  private failed(error: HttpErrorResponse) {
    this.busy.set(false);
    if (error.status === 409 || error.status === 403 || error.status === 404) {
      // The approval moved, was decided or is no longer yours: show the current list.
      this.load(
        error.status === 409
          ? (error.error?.title ?? 'This approval changed.') + '. The list was refreshed.'
          : 'You can no longer decide that approval. The list was refreshed.',
      );
      return;
    }
    this.message.set(
      error.status === 400
        ? (error.error?.detail ?? 'Check the decision.')
        : 'Approvals unavailable. Check your permissions and connection.',
    );
  }
}
