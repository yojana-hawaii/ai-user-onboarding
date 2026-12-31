import { Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Subject, catchError, of, switchMap } from 'rxjs';
import { employmentTypes } from '../worker-verification';
import { fromHonolulu } from '../delegation';

interface Option {
  id: number;
  label: string;
}
export interface Lookups {
  locations: Option[];
  departments: Option[];
  jobTitles: Option[];
  specialties: Option[];
}
interface EmployeeSummary {
  id: number;
  legalFirstName: string;
  legalLastName: string;
  preferredName: string | null;
  username: string;
}
interface MatchedGroup {
  groupType: string;
  groupName: string;
  groupIdentifier: string;
  isRequired: boolean;
}
export interface MatchedTemplate {
  id: number;
  name: string;
  version: number;
  matchedOn: string;
  groups: MatchedGroup[];
}
export interface ResolvedAccess {
  templates: MatchedTemplate[];
  m365LicenseSku: string | null;
  licenseRequiresReview: boolean;
  ehrAccessRequired: boolean;
}
interface Submitted {
  requestId: number;
  username: string;
  email: string;
}
type Dimension = keyof Lookups;
/** Selected option IDs and the primary among them, per dimension. */
type Selection = Record<Dimension, { ids: number[]; primary: number | null }>;

const empty = (): Selection => ({
  departments: { ids: [], primary: null },
  locations: { ids: [], primary: null },
  jobTitles: { ids: [], primary: null },
  specialties: { ids: [], primary: null },
});

@Component({
  selector: 'app-onboarding-wizard',
  styles: `
    form label,
    form select,
    form input:not([type='checkbox']):not([type='radio']) {
      display: block;
    }
    fieldset label {
      display: inline;
    }
    .choice {
      display: flex;
      gap: 1rem;
      align-items: center;
    }
    .card {
      border: 1px solid #ccc;
      border-radius: 4px;
      padding: 0.5rem 1rem;
      margin-block: 0.5rem;
    }
  `,
  template: `
    <section>
      <h1>Onboarding</h1>
      <p>Request access for a new hire in three steps.</p>
      <ol aria-label="Wizard steps">
        @for (title of steps; track title; let index = $index) {
          <li [attr.aria-current]="step() === index + 1 ? 'step' : null">{{ title }}</li>
        }
      </ol>

      @if (submitted(); as done) {
        <h2>Request submitted</h2>
        <p>
          Request {{ done.requestId }} for {{ done.username }} ({{ done.email }}) is waiting for
          manager approval. IT confirms the final username before creating the account.
        </p>
        <button type="button" (click)="restart()">Start another new hire</button>
      } @else if (step() === 1) {
        <form novalidate (submit)="$event.preventDefault(); next()">
          <h2>Step 1: Employee details</h2>
          <p>
            Access is enabled when IT executes the approved request, which can be before the start
            date.
          </p>
          <label for="onb-first">Legal first name</label>
          <input
            id="onb-first"
            maxlength="100"
            required
            [value]="first()"
            (input)="first.set($any($event.target).value); previewUsername()"
          />
          <label for="onb-last">Legal last name</label>
          <input
            id="onb-last"
            maxlength="100"
            required
            [value]="last()"
            (input)="last.set($any($event.target).value); previewUsername()"
          />
          <label for="onb-preferred">Preferred name (optional)</label>
          <input
            id="onb-preferred"
            maxlength="100"
            [value]="preferred()"
            (input)="preferred.set($any($event.target).value)"
          />
          <label for="onb-username">Suggested username</label>
          <input id="onb-username" readonly [value]="username()" />
          <label for="onb-type">Worker type</label>
          <select id="onb-type" (change)="type.set($any($event.target).value)">
            @for (option of employmentTypes; track option) {
              <option [value]="option" [selected]="type() === option">{{ option }}</option>
            }
          </select>
          <label for="onb-start">Start date</label>
          <input
            id="onb-start"
            type="date"
            required
            [value]="start()"
            (input)="start.set($any($event.target).value)"
          />
          <label for="onb-end">End date and time, Honolulu time (optional)</label>
          <input
            id="onb-end"
            type="datetime-local"
            [value]="end()"
            (input)="end.set($any($event.target).value)"
          />
          <label for="onb-manager-search">Manager</label>
          <input
            id="onb-manager-search"
            type="search"
            maxlength="100"
            placeholder="Type a name to search active employees"
            [value]="managerTerm()"
            (input)="searchManagers($any($event.target).value)"
          />
          <select
            id="onb-manager"
            aria-label="Manager matches"
            (change)="managerId.set(+$any($event.target).value || null)"
          >
            <option value="" [selected]="managerId() === null">None selected</option>
            @for (manager of managers(); track manager.id) {
              <option [value]="manager.id" [selected]="managerId() === manager.id">
                {{ manager.legalFirstName }} {{ manager.legalLastName }} ({{ manager.username }})
              </option>
            }
          </select>
          <label>
            <input
              type="checkbox"
              [checked]="noManager()"
              (change)="noManager.set($any($event.target).checked)"
            />
            I confirm this worker has no manager
          </label>
          <button type="submit">Next</button>
        </form>
      } @else if (step() === 2) {
        <form novalidate (submit)="$event.preventDefault(); next()">
          <h2>Step 2: Role and access profile</h2>
          @for (field of fields; track field.key) {
            <fieldset>
              <legend>{{ field.label }}{{ field.optional ? ' (optional)' : '' }}</legend>
              @for (option of lookups()[field.key]; track option.id) {
                <div class="choice">
                  <input
                    type="checkbox"
                    [id]="field.key + '-' + option.id"
                    [checked]="selection()[field.key].ids.includes(option.id)"
                    (change)="toggle(field.key, option.id, $any($event.target).checked)"
                  />
                  <label [for]="field.key + '-' + option.id">{{ option.label }}</label>
                  @if (selection()[field.key].ids.includes(option.id)) {
                    <input
                      type="radio"
                      [name]="field.key + '-primary'"
                      [id]="field.key + '-primary-' + option.id"
                      [checked]="selection()[field.key].primary === option.id"
                      (change)="setPrimary(field.key, option.id)"
                    />
                    <label [for]="field.key + '-primary-' + option.id">Primary</label>
                  }
                </div>
              } @empty {
                <p>No active choices.</p>
              }
            </fieldset>
          }
          <button type="button" (click)="back()">Back</button>
          <button type="submit">Next</button>
        </form>
      } @else {
        <section>
          <h2>Step 3: Access preview and confirm</h2>
          @if (access(); as result) {
            @for (template of result.templates; track template.id) {
              <article class="card">
                <h3>{{ template.name }} (version {{ template.version }})</h3>
                <p>Matched on: {{ template.matchedOn }}</p>
                <ul>
                  @for (group of template.groups; track group.groupIdentifier) {
                    <li>{{ group.groupType }}: {{ group.groupName }}</li>
                  } @empty {
                    <li>No groups</li>
                  }
                </ul>
              </article>
            } @empty {
              <p>
                No access templates match this profile. IT will choose access during its review.
              </p>
            }
            <p>
              Microsoft 365 license:
              {{
                result.m365LicenseSku ??
                  (result.licenseRequiresReview ? 'IT will choose during review' : 'None')
              }}
            </p>
            @if (result.ehrAccessRequired) {
              <p>EHR access is required and is fulfilled through a separate IT ticket.</p>
            }
          }
          <button type="button" [disabled]="busy()" (click)="back()">Back</button>
          <button type="button" [disabled]="busy() || !access()" (click)="submit()">
            Submit request
          </button>
        </section>
      }
      <p role="status" aria-live="polite">{{ message() }}</p>
    </section>
  `,
})
export class OnboardingWizard {
  private readonly http = inject(HttpClient);
  readonly employmentTypes = employmentTypes;
  readonly steps = ['Employee details', 'Role and access profile', 'Access preview and confirm'];
  readonly fields: { key: Dimension; label: string; optional: boolean }[] = [
    { key: 'departments', label: 'Departments', optional: false },
    { key: 'locations', label: 'Work locations', optional: false },
    { key: 'jobTitles', label: 'Job titles', optional: false },
    { key: 'specialties', label: 'Specialties', optional: true },
  ];

  readonly step = signal(1);
  readonly first = signal('');
  readonly last = signal('');
  readonly preferred = signal('');
  readonly username = signal('');
  readonly type = signal('FT');
  readonly start = signal('');
  readonly end = signal('');
  readonly managerTerm = signal('');
  readonly managers = signal<EmployeeSummary[]>([]);
  readonly managerId = signal<number | null>(null);
  readonly noManager = signal(false);
  readonly lookups = signal<Lookups>({
    locations: [],
    departments: [],
    jobTitles: [],
    specialties: [],
  });
  readonly selection = signal<Selection>(empty());
  readonly access = signal<ResolvedAccess | null>(null);
  readonly submitted = signal<Submitted | null>(null);
  readonly busy = signal(false);
  readonly message = signal('');
  readonly names = computed(() => ({ first: this.first().trim(), last: this.last().trim() }));

  private readonly usernames = new Subject<{ first: string; last: string }>();
  private readonly managerSearches = new Subject<string>();

  constructor() {
    // switchMap drops responses for names or search terms that have since changed.
    const usernames = this.usernames
      .pipe(
        switchMap(({ first, last }) =>
          first && last
            ? this.http
                .get<{ username: string }>('/api/employees/preview-username', {
                  params: { firstName: first, lastName: last },
                })
                .pipe(catchError(() => of({ username: '' })))
            : of({ username: '' }),
        ),
      )
      .subscribe(({ username }) => this.username.set(username));
    const managers = this.managerSearches
      .pipe(
        switchMap((term) =>
          term
            ? this.http
                .get<{ items: EmployeeSummary[] }>('/api/employees', {
                  params: { search: term, status: 'Active', pageSize: 25 },
                })
                .pipe(catchError(() => of({ items: [] as EmployeeSummary[] })))
            : of({ items: [] as EmployeeSummary[] }),
        ),
      )
      .subscribe((page) => this.managers.set(page.items));
    inject(DestroyRef).onDestroy(() => {
      usernames.unsubscribe();
      managers.unsubscribe();
    });
  }

  previewUsername() {
    this.usernames.next(this.names());
  }

  searchManagers(term: string) {
    this.managerTerm.set(term);
    this.managerSearches.next(term.trim());
  }

  toggle(key: Dimension, id: number, checked: boolean) {
    this.selection.update((current) => {
      const ids = checked
        ? [...current[key].ids, id]
        : current[key].ids.filter((value) => value !== id);
      // The first choice is primary until HR picks another.
      const primary = ids.includes(current[key].primary ?? -1)
        ? current[key].primary
        : (ids[0] ?? null);
      return { ...current, [key]: { ids, primary } };
    });
  }

  setPrimary(key: Dimension, id: number) {
    this.selection.update((current) => ({ ...current, [key]: { ...current[key], primary: id } }));
  }

  next() {
    this.message.set('');
    if (this.step() === 1) {
      const error = this.detailsError();
      if (error) {
        this.message.set(error);
        return;
      }
      this.step.set(2);
      this.loadLookups();
      return;
    }
    if (this.step() === 2) {
      const missing = this.fields.find(
        (field) => !field.optional && this.selection()[field.key].ids.length === 0,
      );
      if (missing) {
        this.message.set(`Choose at least one ${this.singular(missing.key)}.`);
        return;
      }
      this.step.set(3);
      this.preview();
    }
  }

  back() {
    this.message.set('');
    this.step.update((step) => step - 1);
    if (this.step() === 2) this.loadLookups();
  }

  restart() {
    this.first.set('');
    this.last.set('');
    this.preferred.set('');
    this.username.set('');
    this.type.set('FT');
    this.start.set('');
    this.end.set('');
    this.managerTerm.set('');
    this.managers.set([]);
    this.managerId.set(null);
    this.noManager.set(false);
    this.selection.set(empty());
    this.access.set(null);
    this.submitted.set(null);
    this.message.set('');
    this.step.set(1);
  }

  submit() {
    const access = this.access();
    if (!access) return;
    this.busy.set(true);
    this.message.set('Submitting…');
    const { first, last } = this.names();
    this.http
      .post<Submitted>('/api/onboarding/requests', {
        legalFirstName: first,
        legalLastName: last,
        preferredName: this.preferred().trim() || null,
        employmentType: this.type(),
        startDate: this.start(),
        endAt: this.end() ? fromHonolulu(this.end()) : null,
        managerId: this.noManager() ? null : this.managerId(),
        noManager: this.noManager(),
        ...this.profile(),
        reviewedTemplates: access.templates.map((template) => ({
          id: template.id,
          version: template.version,
        })),
      })
      .subscribe({
        next: (result) => {
          this.busy.set(false);
          this.message.set('');
          this.submitted.set(result);
        },
        error: (error: HttpErrorResponse) => {
          if (error.status === 409 && error.error?.type === 'urn:dahub:onboarding:access-changed') {
            this.preview('Matched access changed since your review. Check the updated preview.');
            return;
          }
          this.failed(error);
        },
      });
  }

  private detailsError() {
    const { first, last } = this.names();
    if (!first || !last) return 'Legal first and last names are required.';
    if (!this.start()) return 'A start date is required.';
    if (this.end()) {
      const end = fromHonolulu(this.end());
      if (new Date(end) <= new Date()) return 'The end time must be in the future.';
      if (this.end().slice(0, 10) < this.start())
        return 'The end time cannot be before the start date.';
    }
    if ((this.managerId() === null) === !this.noManager())
      return 'Select a manager or confirm that the worker has none.';
    return '';
  }

  /** Reloads active choices each time step 2 opens and drops selections that are no longer offered. */
  private loadLookups() {
    this.http.get<Lookups>('/api/onboarding/lookups').subscribe({
      next: (lookups) => {
        this.lookups.set(lookups);
        this.selection.update((current) => {
          const next = empty();
          for (const field of this.fields) {
            const offered = new Set(lookups[field.key].map((option) => option.id));
            const ids = current[field.key].ids.filter((id) => offered.has(id));
            const primary = ids.includes(current[field.key].primary ?? -1)
              ? current[field.key].primary
              : (ids[0] ?? null);
            next[field.key] = { ids, primary };
          }
          return next;
        });
      },
      error: (error: HttpErrorResponse) => this.failed(error),
    });
  }

  private preview(message = '') {
    this.busy.set(true);
    this.access.set(null);
    this.http.post<ResolvedAccess>('/api/onboarding/preview', this.profile()).subscribe({
      next: (access) => {
        this.busy.set(false);
        this.access.set(access);
        this.message.set(message);
      },
      error: (error: HttpErrorResponse) => this.failed(error),
    });
  }

  private profile() {
    const rows = (key: Dimension) =>
      this.selection()[key].ids.map((id) => ({
        id,
        isPrimary: id === this.selection()[key].primary,
      }));
    return {
      departments: rows('departments'),
      locations: rows('locations'),
      jobTitles: rows('jobTitles'),
      specialties: rows('specialties'),
    };
  }

  private singular(key: Dimension) {
    return {
      departments: 'department',
      locations: 'location',
      jobTitles: 'job title',
      specialties: 'specialty',
    }[key];
  }

  private failed(error: HttpErrorResponse) {
    this.busy.set(false);
    this.message.set(
      error.status === 400
        ? (error.error?.detail ?? 'Check the request details.')
        : error.status === 409
          ? 'Another change conflicted with this request. Review it and submit again.'
          : error.status === 503
            ? 'New-hire submission is not configured yet. Contact IT.'
            : 'Onboarding unavailable. Check your permissions and connection.',
    );
  }
}
