import { Component, inject, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute } from '@angular/router';

export interface DelegationView {
  id: number;
  delegateUserId: number;
  delegateName: string;
  assignedByUPN: string;
  startsAt: string;
  endsAt: string;
  createdAt: string;
  revokedAt: string | null;
  revokedByUPN: string | null;
  status: 'Scheduled' | 'Active' | 'Expired' | 'Revoked';
}
interface DelegationList {
  managerEmployeeId: number;
  managerName: string;
  delegations: DelegationView[];
}
interface Option {
  id: number;
  displayName?: string;
  name?: string;
  username?: string;
}

// Honolulu has no daylight saving time, so a fixed offset converts entered wall-clock times exactly.
const honoluluOffset = '-10:00';
const honolulu = new Intl.DateTimeFormat('en-US', {
  timeZone: 'Pacific/Honolulu',
  dateStyle: 'medium',
  timeStyle: 'short',
});

/** Formats a UTC instant in Honolulu time. */
export function honoluluTime(utc: string) {
  return `${honolulu.format(new Date(utc))} HST`;
}

/** Converts a datetime-local value entered in Honolulu time to a UTC ISO instant. */
export function fromHonolulu(local: string) {
  return new Date(`${local}:00${honoluluOffset}`).toISOString();
}

@Component({
  selector: 'app-delegation',
  styles: `
    .table-scroll {
      overflow-x: auto;
    }
    form label,
    form select,
    form input {
      display: block;
    }
  `,
  template: `
    <section>
      <h1>{{ backup ? 'Delegation backup' : 'Approval delegation' }}</h1>
      <p>
        A delegate approves on the manager's behalf only between the start and end times, which are
        shown and entered in Honolulu time. Escalation still follows the manager's own reporting
        line and deadlines. To change dates, revoke the delegation and assign a new one.
      </p>

      @if (backup) {
        <form (submit)="$event.preventDefault(); findManagers()">
          <label for="manager-search">Find manager</label>
          <input
            id="manager-search"
            type="search"
            maxlength="100"
            [value]="managerTerm()"
            (input)="managerTerm.set($any($event.target).value)"
          />
          <button type="submit" [disabled]="busy()">Find</button>
          <label for="manager-select">Manager</label>
          <select id="manager-select" (change)="chooseManager($any($event.target).value)">
            <option value="">Choose…</option>
            @for (manager of managers(); track manager.id) {
              <option [value]="manager.id">{{ manager.name }} ({{ manager.username }})</option>
            }
          </select>
        </form>
      }

      @if (list(); as current) {
        <h2>Delegations for {{ current.managerName }}</h2>
        <div class="table-scroll">
          <table>
            <thead>
              <tr>
                <th scope="col">Delegate</th>
                <th scope="col">Starts</th>
                <th scope="col">Ends</th>
                <th scope="col">Status</th>
                <th scope="col">Assigned by</th>
                <th scope="col">Revoked</th>
                <th scope="col">Actions</th>
              </tr>
            </thead>
            <tbody>
              @for (row of current.delegations; track row.id) {
                <tr>
                  <td>{{ row.delegateName }}</td>
                  <td>{{ time(row.startsAt) }}</td>
                  <td>{{ time(row.endsAt) }}</td>
                  <td>{{ row.status }}</td>
                  <td>{{ row.assignedByUPN }}</td>
                  <td>
                    @if (row.revokedAt) {
                      {{ time(row.revokedAt) }} by {{ row.revokedByUPN }}
                    }
                  </td>
                  <td>
                    @if (row.status === 'Active' || row.status === 'Scheduled') {
                      <button type="button" [disabled]="busy()" (click)="revoke(row)">
                        Revoke
                      </button>
                    }
                  </td>
                </tr>
              } @empty {
                <tr>
                  <td colspan="7">No delegations yet.</td>
                </tr>
              }
            </tbody>
          </table>
        </div>

        <form (submit)="$event.preventDefault(); assign()">
          <h2>Assign a delegate</h2>
          <label for="delegate-search">Find delegate</label>
          <input
            id="delegate-search"
            type="search"
            maxlength="100"
            [value]="delegateTerm()"
            (input)="delegateTerm.set($any($event.target).value)"
          />
          <button type="button" [disabled]="busy()" (click)="findDelegates()">Find</button>
          <label for="delegate-select">Delegate</label>
          <select id="delegate-select" (change)="delegateId.set($any($event.target).value)">
            <option value="" [selected]="!delegateId()">Choose…</option>
            @for (option of delegates(); track option.id) {
              <option [value]="option.id" [selected]="delegateId() === '' + option.id">
                {{ option.displayName }}
              </option>
            }
          </select>
          <label for="delegate-start">Starts (Honolulu time)</label>
          <input
            id="delegate-start"
            type="datetime-local"
            required
            [value]="startsAt()"
            (input)="startsAt.set($any($event.target).value)"
          />
          <label for="delegate-end">Ends (Honolulu time)</label>
          <input
            id="delegate-end"
            type="datetime-local"
            required
            [value]="endsAt()"
            (input)="endsAt.set($any($event.target).value)"
          />
          <button type="submit" [disabled]="busy()">Assign delegate</button>
        </form>
      }
      <p role="status" aria-live="polite">{{ message() }}</p>
    </section>
  `,
})
export class Delegation {
  private readonly http = inject(HttpClient);
  readonly backup = inject(ActivatedRoute).snapshot.data['mode'] === 'backup';
  readonly managerTerm = signal('');
  readonly managers = signal<Option[]>([]);
  readonly list = signal<DelegationList | null>(null);
  readonly delegateTerm = signal('');
  readonly delegates = signal<Option[]>([]);
  readonly delegateId = signal('');
  readonly startsAt = signal('');
  readonly endsAt = signal('');
  readonly busy = signal(false);
  readonly message = signal('');
  readonly time = honoluluTime;

  constructor() {
    if (!this.backup) this.load(null);
  }

  findManagers() {
    this.http
      .get<Option[]>('/api/delegations/managers', {
        params: { search: this.managerTerm().trim() },
      })
      .subscribe({
        next: (managers) => this.managers.set(managers),
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  chooseManager(value: string) {
    this.list.set(null);
    if (value) this.load(Number(value));
  }

  findDelegates() {
    const manager = this.list()?.managerEmployeeId;
    if (manager === undefined) return;
    this.http
      .get<Option[]>('/api/delegations/delegates', {
        params: { managerId: manager, search: this.delegateTerm().trim() },
      })
      .subscribe({
        next: (delegates) => this.delegates.set(delegates),
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  assign() {
    const current = this.list();
    if (!current) return;
    if (!this.delegateId() || !this.startsAt() || !this.endsAt()) {
      this.message.set('Choose a delegate and both start and end times.');
      return;
    }
    if (this.endsAt() <= this.startsAt()) {
      this.message.set('The end must be after the start.');
      return;
    }
    this.busy.set(true);
    this.message.set('Assigning…');
    this.http
      .post('/api/delegations', {
        managerEmployeeId: current.managerEmployeeId,
        delegateUserId: Number(this.delegateId()),
        startsAt: fromHonolulu(this.startsAt()),
        endsAt: fromHonolulu(this.endsAt()),
      })
      .subscribe({
        next: () => {
          this.delegateId.set('');
          this.startsAt.set('');
          this.endsAt.set('');
          this.load(current.managerEmployeeId, 'Delegate assigned.');
        },
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  revoke(row: DelegationView) {
    const current = this.list();
    if (!current) return;
    this.busy.set(true);
    this.http.post(`/api/delegations/${row.id}/revoke`, {}).subscribe({
      next: () =>
        this.load(current.managerEmployeeId, `Delegation to ${row.delegateName} revoked.`),
      error: (error: HttpErrorResponse) => this.failed(error),
    });
  }

  private load(manager: number | null, message = '') {
    this.busy.set(true);
    this.http
      .get<DelegationList>('/api/delegations', {
        params: manager === null ? {} : { managerId: manager },
      })
      .subscribe({
        next: (list) => {
          this.list.set(list);
          this.busy.set(false);
          this.message.set(message);
        },
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  private failed(error: HttpErrorResponse) {
    this.busy.set(false);
    this.message.set(
      error.status === 400
        ? (error.error?.detail ?? 'Check the delegation details.')
        : error.status === 409
          ? (error.error?.title ?? 'This delegation changed. Reload and try again.')
          : error.status === 404
            ? 'That manager or delegation no longer exists.'
            : error.status === 403
              ? 'You can manage only your own delegations.'
              : 'Delegation unavailable. Check your permissions and connection.',
    );
  }
}
