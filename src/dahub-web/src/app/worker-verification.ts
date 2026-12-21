import { Component, inject, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';

export interface PendingWorker {
  id: number;
  legalFirstName: string;
  legalLastName: string;
  preferredName: string | null;
  username: string;
  email: string;
  employmentType: string;
  managerId: number | null;
  startDate: string | null;
  endDate: string | null;
  importedAt: string | null;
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

export const employmentTypes = ['FT', 'PT', 'Contractor', 'Volunteer', 'Student', 'Temporary'];

@Component({
  selector: 'app-worker-verification',
  styles: `
    .table-scroll {
      overflow-x: auto;
    }
    form label,
    form select,
    form input:not([type='checkbox']) {
      display: block;
    }
  `,
  template: `
    <section>
      <h1>Verify imported workers</h1>
      <p>
        Imported workers cannot enter lifecycle requests until HR confirms their identity, manager,
        worker type, dates and primary assignments.
      </p>
      <div class="table-scroll">
        <table>
          <thead>
            <tr>
              <th scope="col">Name</th>
              <th scope="col">Username</th>
              <th scope="col">Email</th>
              <th scope="col">Actions</th>
            </tr>
          </thead>
          <tbody>
            @for (worker of workers(); track worker.id) {
              <tr>
                <td>{{ worker.legalFirstName }} {{ worker.legalLastName }}</td>
                <td>{{ worker.username }}</td>
                <td>{{ worker.email }}</td>
                <td>
                  <button type="button" [disabled]="busy()" (click)="open(worker)">Verify</button>
                </td>
              </tr>
            } @empty {
              <tr>
                <td colspan="4">No imported workers are waiting for HR verification.</td>
              </tr>
            }
          </tbody>
        </table>
      </div>

      @if (current(); as worker) {
        <form (submit)="$event.preventDefault(); verify()">
          <h2>Verify {{ worker.username }}</h2>
          <label for="verify-first">Legal first name</label>
          <input
            id="verify-first"
            maxlength="100"
            required
            [value]="form()['legalFirstName']"
            (input)="set('legalFirstName', $any($event.target).value)"
          />
          <label for="verify-last">Legal last name</label>
          <input
            id="verify-last"
            maxlength="100"
            required
            [value]="form()['legalLastName']"
            (input)="set('legalLastName', $any($event.target).value)"
          />
          <label for="verify-preferred">Preferred name</label>
          <input
            id="verify-preferred"
            maxlength="100"
            [value]="form()['preferredName']"
            (input)="set('preferredName', $any($event.target).value)"
          />
          <label for="verify-type">Worker type</label>
          <select id="verify-type" (change)="set('employmentType', $any($event.target).value)">
            @for (type of employmentTypes; track type) {
              <option [value]="type" [selected]="form()['employmentType'] === type">
                {{ type }}
              </option>
            }
          </select>
          <label for="verify-start">Start date</label>
          <input
            id="verify-start"
            type="date"
            required
            [value]="form()['startDate']"
            (input)="set('startDate', $any($event.target).value)"
          />
          <label for="verify-end">End date (optional)</label>
          <input
            id="verify-end"
            type="date"
            [value]="form()['endDate']"
            (input)="set('endDate', $any($event.target).value)"
          />
          @for (field of assignmentFields; track field.name) {
            <label [for]="'verify-' + field.name">{{ field.label }}</label>
            <select
              [id]="'verify-' + field.name"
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
          <label for="manager-search">Find manager</label>
          <input
            id="manager-search"
            type="search"
            maxlength="100"
            [value]="managerTerm()"
            (input)="managerTerm.set($any($event.target).value)"
          />
          <button type="button" [disabled]="busy()" (click)="findManagers()">Find</button>
          <label for="verify-manager">Manager</label>
          <select id="verify-manager" (change)="set('managerId', $any($event.target).value)">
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
          <button type="submit" [disabled]="busy()">Confirm verification</button>
          <button type="button" [disabled]="busy()" (click)="current.set(null)">Cancel</button>
        </form>
      }
      <p role="status" aria-live="polite">{{ message() }}</p>
    </section>
  `,
})
export class WorkerVerification {
  private readonly http = inject(HttpClient);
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
  readonly workers = signal<PendingWorker[]>([]);
  readonly lookups = signal<Lookups>({
    locations: [],
    departments: [],
    jobTitles: [],
    specialties: [],
  });
  readonly current = signal<PendingWorker | null>(null);
  readonly form = signal<Form>({});
  readonly managerTerm = signal('');
  readonly managers = signal<EmployeeSummary[]>([]);
  readonly busy = signal(false);
  readonly message = signal('');

  constructor() {
    this.load();
  }

  set(name: string, value: string | boolean) {
    this.form.update((form) => ({ ...form, [name]: value }));
  }

  open(worker: PendingWorker) {
    this.current.set(worker);
    this.managers.set([]);
    this.managerTerm.set('');
    this.message.set('');
    this.form.set({
      legalFirstName: worker.legalFirstName,
      legalLastName: worker.legalLastName,
      preferredName: worker.preferredName ?? '',
      employmentType: worker.employmentType,
      startDate: worker.startDate ?? '',
      endDate: worker.endDate ?? '',
      departmentId: '',
      locationId: '',
      jobTitleId: '',
      specialtyId: '',
      managerId: '',
      noManager: false,
    });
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
          this.managers.set(page.items.filter((item) => item.id !== this.current()?.id)),
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  verify() {
    const worker = this.current();
    if (!worker) return;
    const form = this.form();
    const text = (name: string) => String(form[name] ?? '').trim();
    const id = (name: string) => (text(name) ? Number(text(name)) : null);
    if (!text('legalFirstName') || !text('legalLastName') || !text('startDate')) {
      this.message.set('Legal names and start date are required.');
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
    this.message.set('Verifying…');
    this.http
      .post(`/api/workers/${worker.id}/verify`, {
        legalFirstName: text('legalFirstName'),
        legalLastName: text('legalLastName'),
        preferredName: text('preferredName') || null,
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
        next: () => {
          this.current.set(null);
          this.load(`${worker.username} is HR-verified.`);
        },
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  private load(message = '') {
    this.busy.set(true);
    this.http.get<PendingWorker[]>('/api/workers/pending').subscribe({
      next: (workers) => {
        this.workers.set(workers);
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
        ? (error.error?.detail ?? 'Check the verification details.')
        : error.status === 409
          ? 'This worker changed or was already verified. Reload the list.'
          : error.status === 404
            ? 'That worker no longer exists. Reload the list.'
            : 'Worker verification unavailable. Check your permissions and connection.',
    );
  }
}
