import { Component, inject, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute } from '@angular/router';
import { employmentTypes } from './worker-verification';

export interface RehireCandidate {
  id: number;
  legalFirstName: string;
  legalLastName: string;
  preferredName: string | null;
  username: string;
  status: string;
  pendingPeriodId: number | null;
}
export interface PeriodView {
  id: number;
  employmentType: string;
  startDate: string | null;
  endAt: string | null;
  accountId: number | null;
  rehire: boolean;
  accountDecision: string | null;
  accountDecisionByUPN: string | null;
  accountDecisionAt: string | null;
  accountDecisionReason: string | null;
  createdAt: string;
}
export interface AccountView {
  id: number;
  username: string;
  email: string;
  adObjectGuid: string | null;
  entraObjectId: string | null;
  linkedAt: string;
  retiredAt: string | null;
}
export interface WorkerHistory {
  id: number;
  legalFirstName: string;
  legalLastName: string;
  username: string;
  employmentType: string;
  status: string;
  verificationStatus: string;
  pendingPeriodId: number | null;
  periods: PeriodView[];
  accounts: AccountView[];
  proposedAccess: {
    templates: { id: number; name: string; matchedOn: string }[];
    groups: { groupName: string; isRequired: boolean }[];
    m365LicenseSku: string | null;
    licenseRequiresReview: boolean;
    ehrAccessRequired: boolean;
  };
}
interface Option {
  id: number;
  label: string;
}
interface Lookups {
  locations: Option[];
  departments: Option[];
  jobTitles: Option[];
  specialties: Option[];
}
interface EmployeeSummary {
  id: number;
  legalFirstName: string;
  legalLastName: string;
  username: string;
}
type Form = Record<string, string | boolean>;

const blankRehire: Form = {
  employmentType: 'FT',
  startDate: '',
  endDate: '',
  departmentId: '',
  locationId: '',
  jobTitleId: '',
  specialtyId: '',
  managerId: '',
  noManager: false,
};

/**
 * WRK-03 rehire. HR (mode "hr") opens a new employment period for a separated worker; IT (mode "it") records
 * whether that period reuses one of the person's own accounts or needs a replacement. Both see the full period and
 * account history and the access freshly evaluated from the current assignments.
 */
@Component({
  selector: 'app-rehire',
  styles: `
    .table-scroll {
      overflow-x: auto;
    }
    form label,
    form select,
    form textarea,
    form input:not([type='checkbox']):not([type='radio']) {
      display: block;
    }
  `,
  template: `
    <section>
      <h1>{{ hr ? 'Rehire workers' : 'Rehire account decisions' }}</h1>
      <p>
        {{
          hr
            ? 'Start a new employment period for an offboarded or disabled worker. Earlier periods and accounts are kept, and access is evaluated again from the assignments you confirm.'
            : 'Choose whether a rehired worker reuses one of their own accounts or needs a replacement. Earlier periods and accounts are kept.'
        }}
      </p>
      <form (submit)="$event.preventDefault(); search()">
        <label for="rehire-search">Find worker</label>
        <input
          id="rehire-search"
          type="search"
          maxlength="100"
          [value]="term()"
          (input)="term.set($any($event.target).value)"
        />
        <button type="submit" [disabled]="busy()">Search</button>
      </form>
      <div class="table-scroll">
        <table>
          <thead>
            <tr>
              <th scope="col">Name</th>
              <th scope="col">Username</th>
              <th scope="col">Status</th>
              <th scope="col">Account decision</th>
              <th scope="col">Actions</th>
            </tr>
          </thead>
          <tbody>
            @for (worker of candidates(); track worker.id) {
              <tr>
                <td>{{ worker.legalFirstName }} {{ worker.legalLastName }}</td>
                <td>{{ worker.username }}</td>
                <td>{{ worker.status }}</td>
                <td>{{ worker.pendingPeriodId ? 'Waiting for IT' : '—' }}</td>
                <td>
                  <button type="button" [disabled]="busy()" (click)="open(worker.id)">
                    History
                  </button>
                </td>
              </tr>
            } @empty {
              <tr>
                <td colspan="5">No workers are waiting for a rehire or an account decision.</td>
              </tr>
            }
          </tbody>
        </table>
      </div>

      @if (history(); as worker) {
        <h2>{{ worker.legalFirstName }} {{ worker.legalLastName }} ({{ worker.username }})</h2>
        <p>Status: {{ worker.status }} · Current worker type: {{ worker.employmentType }}</p>
        <h3>Employment periods</h3>
        <div class="table-scroll">
          <table>
            <thead>
              <tr>
                <th scope="col">Period</th>
                <th scope="col">Worker type</th>
                <th scope="col">Start date</th>
                <th scope="col">Account</th>
                <th scope="col">IT decision</th>
                <th scope="col">Reason</th>
              </tr>
            </thead>
            <tbody>
              @for (period of worker.periods; track period.id) {
                <tr>
                  <td>{{ period.rehire ? 'Rehire' : 'First' }} #{{ period.id }}</td>
                  <td>{{ period.employmentType }}</td>
                  <td>{{ period.startDate ?? 'Unknown' }}</td>
                  <td>{{ accountName(worker, period.accountId) }}</td>
                  <td>
                    @if (period.accountDecision) {
                      {{ period.accountDecision }} by {{ period.accountDecisionByUPN }}
                    } @else {
                      {{ period.rehire ? 'Pending' : '—' }}
                    }
                  </td>
                  <td>{{ period.accountDecisionReason ?? '' }}</td>
                </tr>
              }
            </tbody>
          </table>
        </div>
        <h3>Accounts</h3>
        <div class="table-scroll">
          <table>
            <thead>
              <tr>
                <th scope="col">Username</th>
                <th scope="col">Email</th>
                <th scope="col">Linked</th>
                <th scope="col">Retired</th>
              </tr>
            </thead>
            <tbody>
              @for (account of worker.accounts; track account.id) {
                <tr>
                  <td>{{ account.username }}</td>
                  <td>{{ account.email }}</td>
                  <td>{{ account.linkedAt.slice(0, 10) }}</td>
                  <td>{{ account.retiredAt ? account.retiredAt.slice(0, 10) : '—' }}</td>
                </tr>
              } @empty {
                <tr>
                  <td colspan="4">No accounts are linked.</td>
                </tr>
              }
            </tbody>
          </table>
        </div>
        <h3>Proposed access (evaluated now)</h3>
        <ul>
          @for (template of worker.proposedAccess.templates; track template.id) {
            <li>{{ template.name }} — {{ template.matchedOn }}</li>
          } @empty {
            <li>No access template matches the current assignments.</li>
          }
        </ul>
        <p>
          License:
          {{
            worker.proposedAccess.licenseRequiresReview
              ? 'IT review required'
              : (worker.proposedAccess.m365LicenseSku ?? 'None')
          }}
          · Groups: {{ worker.proposedAccess.groups.length }} · EHR access:
          {{ worker.proposedAccess.ehrAccessRequired ? 'Required' : 'Not required' }}
        </p>

        @if (hr && (worker.status === 'Offboarded' || worker.status === 'Disabled')) {
          <form (submit)="$event.preventDefault(); rehire()">
            <h3>Start a new employment period</h3>
            <label for="rehire-type">Worker type</label>
            <select id="rehire-type" (change)="set('employmentType', $any($event.target).value)">
              @for (type of employmentTypes; track type) {
                <option [value]="type" [selected]="form()['employmentType'] === type">
                  {{ type }}
                </option>
              }
            </select>
            <label for="rehire-start">Start date</label>
            <input
              id="rehire-start"
              type="date"
              required
              [value]="form()['startDate']"
              (input)="set('startDate', $any($event.target).value)"
            />
            <label for="rehire-end">End date (optional)</label>
            <input
              id="rehire-end"
              type="date"
              [value]="form()['endDate']"
              (input)="set('endDate', $any($event.target).value)"
            />
            @for (field of assignmentFields; track field.name) {
              <label [for]="'rehire-' + field.name">{{ field.label }}</label>
              <select
                [id]="'rehire-' + field.name"
                (change)="set(field.name, $any($event.target).value)"
              >
                <option value="" [selected]="!form()[field.name]">
                  {{ field.optional ? 'None' : 'Choose…' }}
                </option>
                @for (option of lookups()[field.list]; track option.id) {
                  <option [value]="option.id" [selected]="form()[field.name] === '' + option.id">
                    {{ option.label }}
                  </option>
                }
              </select>
            }
            <label for="rehire-manager-search">Find manager</label>
            <input
              id="rehire-manager-search"
              type="search"
              maxlength="100"
              [value]="managerTerm()"
              (input)="managerTerm.set($any($event.target).value)"
            />
            <button type="button" [disabled]="busy()" (click)="findManagers()">Find</button>
            <label for="rehire-manager">Manager</label>
            <select id="rehire-manager" (change)="set('managerId', $any($event.target).value)">
              <option value="" [selected]="!form()['managerId']">None selected</option>
              @for (manager of managers(); track manager.id) {
                <option [value]="manager.id" [selected]="form()['managerId'] === '' + manager.id">
                  {{ manager.legalFirstName }} {{ manager.legalLastName }} ({{ manager.username }})
                </option>
              }
            </select>
            <label>
              <input
                type="checkbox"
                [checked]="form()['noManager'] === true"
                (change)="set('noManager', $any($event.target).checked)"
              />
              I confirm this worker has no manager
            </label>
            <button type="submit" [disabled]="busy()">Start rehire</button>
          </form>
        }

        @if (!hr && worker.pendingPeriodId) {
          <form (submit)="$event.preventDefault(); decide()">
            <h3>Account decision for period #{{ worker.pendingPeriodId }}</h3>
            <label>
              <input
                type="radio"
                name="decision"
                value="Reuse"
                [checked]="decision()['decision'] === 'Reuse'"
                (change)="choose('decision', 'Reuse')"
              />
              Reuse one of this worker's accounts
            </label>
            <label>
              <input
                type="radio"
                name="decision"
                value="Replace"
                [checked]="decision()['decision'] === 'Replace'"
                (change)="choose('decision', 'Replace')"
              />
              Replace with a new account (provisioned later)
            </label>
            @if (decision()['decision'] === 'Reuse') {
              <label for="decision-account">Account to reuse</label>
              <select
                id="decision-account"
                (change)="choose('accountId', $any($event.target).value)"
              >
                <option value="" [selected]="!decision()['accountId']">Choose…</option>
                @for (account of reusable(worker); track account.id) {
                  <option
                    [value]="account.id"
                    [selected]="decision()['accountId'] === '' + account.id"
                  >
                    {{ account.username }} ({{ account.email }})
                  </option>
                }
              </select>
            }
            <label for="decision-reason">Reason (no patient information)</label>
            <textarea
              id="decision-reason"
              maxlength="500"
              required
              [value]="decision()['reason']"
              (input)="choose('reason', $any($event.target).value)"
            ></textarea>
            <button type="submit" [disabled]="busy()">Record decision</button>
          </form>
        }
      }
      <p role="status" aria-live="polite">{{ message() }}</p>
    </section>
  `,
})
export class Rehire {
  private readonly http = inject(HttpClient);
  readonly hr = inject(ActivatedRoute).snapshot.data['mode'] === 'hr';
  readonly employmentTypes = employmentTypes;
  readonly assignmentFields = [
    {
      name: 'departmentId',
      label: 'Primary department',
      list: 'departments' as const,
      optional: false,
    },
    { name: 'locationId', label: 'Primary location', list: 'locations' as const, optional: false },
    { name: 'jobTitleId', label: 'Primary job title', list: 'jobTitles' as const, optional: false },
    {
      name: 'specialtyId',
      label: 'Primary specialty',
      list: 'specialties' as const,
      optional: true,
    },
  ];
  readonly term = signal('');
  readonly candidates = signal<RehireCandidate[]>([]);
  readonly history = signal<WorkerHistory | null>(null);
  readonly lookups = signal<Lookups>({
    locations: [],
    departments: [],
    jobTitles: [],
    specialties: [],
  });
  readonly form = signal<Form>({ ...blankRehire });
  readonly decision = signal<Record<string, string>>({ decision: '', accountId: '', reason: '' });
  readonly managerTerm = signal('');
  readonly managers = signal<EmployeeSummary[]>([]);
  readonly busy = signal(false);
  readonly message = signal('');

  constructor() {
    this.search();
  }

  set(name: string, value: string | boolean) {
    this.form.update((form) => ({ ...form, [name]: value }));
  }

  choose(name: string, value: string) {
    this.decision.update((decision) => ({ ...decision, [name]: value }));
  }

  accountName(worker: WorkerHistory, id: number | null) {
    if (id === null) return 'Not selected';
    return worker.accounts.find((account) => account.id === id)?.username ?? `#${id}`;
  }

  reusable(worker: WorkerHistory) {
    return worker.accounts.filter((account) => !account.retiredAt);
  }

  search(message = '') {
    this.busy.set(true);
    const term = this.term().trim();
    this.http
      .get<RehireCandidate[]>('/api/workers/rehires', { params: term ? { search: term } : {} })
      .subscribe({
        next: (candidates) => {
          this.candidates.set(candidates);
          this.busy.set(false);
          this.message.set(message);
        },
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  open(id: number) {
    this.busy.set(true);
    this.history.set(null);
    this.message.set('');
    this.form.set({ ...blankRehire });
    this.decision.set({ decision: '', accountId: '', reason: '' });
    this.managers.set([]);
    this.managerTerm.set('');
    this.http.get<WorkerHistory>(`/api/workers/${id}/history`).subscribe({
      next: (history) => this.show(history),
      error: (error: HttpErrorResponse) => this.failed(error),
    });
    if (this.hr)
      this.http.get<Lookups>('/api/onboarding/lookups').subscribe({
        next: (lookups) => this.lookups.set(lookups),
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  findManagers() {
    const term = this.managerTerm().trim();
    this.http
      .get<{ items: EmployeeSummary[] }>('/api/employees', {
        params: { search: term, pageSize: 25 },
      })
      .subscribe({
        next: (page) =>
          this.managers.set(page.items.filter((item) => item.id !== this.history()?.id)),
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  rehire() {
    const worker = this.history();
    if (!worker) return;
    const form = this.form();
    const text = (name: string) => String(form[name] ?? '').trim();
    const id = (name: string) => (text(name) ? Number(text(name)) : null);
    if (!text('startDate')) {
      this.message.set('Start date is required.');
      return;
    }
    if (!id('departmentId') || !id('locationId') || !id('jobTitleId')) {
      this.message.set('Choose a primary department, location and job title.');
      return;
    }
    if (!id('managerId') === (form['noManager'] !== true)) {
      this.message.set('Select a manager or confirm that the worker has none.');
      return;
    }
    this.busy.set(true);
    this.message.set('Starting rehire…');
    this.http
      .post<WorkerHistory>(`/api/workers/${worker.id}/rehire`, {
        employmentType: text('employmentType'),
        startDate: text('startDate'),
        endDate: text('endDate') || null,
        departmentId: id('departmentId'),
        locationId: id('locationId'),
        jobTitleId: id('jobTitleId'),
        specialtyId: id('specialtyId'),
        managerId: id('managerId'),
        noManager: form['noManager'] === true,
      })
      .subscribe({
        next: (history) => {
          this.show(history);
          this.search(
            `${worker.username} has a new employment period. IT now records the account decision.`,
          );
        },
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  decide() {
    const worker = this.history();
    if (!worker?.pendingPeriodId) return;
    const { decision, accountId, reason } = this.decision();
    if (decision !== 'Reuse' && decision !== 'Replace') {
      this.message.set('Choose Reuse or Replace.');
      return;
    }
    if (decision === 'Reuse' && !accountId) {
      this.message.set('Choose the account to reuse.');
      return;
    }
    if (!reason.trim()) {
      this.message.set('A reason is required.');
      return;
    }
    this.busy.set(true);
    this.message.set('Recording decision…');
    this.http
      .post<WorkerHistory>(`/api/workers/periods/${worker.pendingPeriodId}/account-decision`, {
        decision,
        accountId: decision === 'Reuse' ? Number(accountId) : null,
        reason: reason.trim(),
      })
      .subscribe({
        next: (history) => {
          this.show(history);
          this.search(`${decision} recorded for ${worker.username}.`);
        },
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  private show(history: WorkerHistory) {
    this.history.set(history);
    this.busy.set(false);
  }

  private failed(error: HttpErrorResponse) {
    this.busy.set(false);
    this.message.set(
      error.status === 400
        ? (error.error?.detail ?? 'Check the rehire details.')
        : error.status === 409
          ? (error.error?.title ?? 'This worker changed. Reload and try again.')
          : error.status === 404
            ? 'That worker or period no longer exists. Reload the list.'
            : 'Rehire unavailable. Check your permissions and connection.',
    );
  }
}
