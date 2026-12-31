import { Component, inject, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';

export interface WorkerCandidate {
  objectGuid: string;
  entraObjectId: string | null;
  givenName: string | null;
  surname: string | null;
  username: string | null;
  email: string | null;
  employmentType: string | null;
  enabled: boolean;
  outcome: 'New' | 'AlreadyImported' | 'Review';
  reasons: string[];
  employeeId: number | null;
}

interface ImportResult {
  objectGuid: string;
  outcome: 'Created' | 'AlreadyImported' | 'Review' | 'NotFound';
  reasons: string[];
  employeeId: number | null;
}

export const reviewReasons: Record<string, string> = {
  disabled: 'Account is disabled',
  'given-name': 'Missing or invalid given name',
  surname: 'Missing or invalid surname',
  username: 'Missing or invalid username',
  email: 'Missing or invalid email',
  'worker-type': 'Missing or unsupported worker type',
  'entra-id': 'Invalid Entra object ID',
  'entra-conflict': 'Entra ID is linked to a different account',
  'person-match': 'An app record already uses this identity, username or email',
  'duplicate-in-selection': 'Another directory account shares this username or email',
};

@Component({
  selector: 'app-worker-import',
  styles: `
    .table-scroll {
      overflow-x: auto;
    }
  `,
  template: `
    <section>
      <h1>Import existing workers</h1>
      <p>
        Import links existing directory accounts to new app records awaiting HR verification. It
        does not create, change or disable any account, group or license.
      </p>
      <form (submit)="$event.preventDefault(); search()">
        <label for="directory-search">Search the directory</label>
        <input
          id="directory-search"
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
              <th scope="col">Select</th>
              <th scope="col">Name</th>
              <th scope="col">Username</th>
              <th scope="col">Email</th>
              <th scope="col">Worker type</th>
              <th scope="col">Entra link</th>
              <th scope="col">Result</th>
            </tr>
          </thead>
          <tbody>
            @for (user of candidates(); track user.objectGuid) {
              <tr>
                <td>
                  <input
                    type="checkbox"
                    [attr.aria-label]="'Select ' + displayName(user)"
                    [disabled]="busy() || user.outcome !== 'New'"
                    [checked]="selected().has(user.objectGuid)"
                    (change)="toggle(user.objectGuid, $any($event.target).checked)"
                  />
                </td>
                <td>{{ displayName(user) }}</td>
                <td>{{ user.username }}</td>
                <td>{{ user.email }}</td>
                <td>{{ user.employmentType }}</td>
                <td>{{ user.entraObjectId ? 'Linked' : 'None' }}</td>
                <td>
                  @if (user.outcome === 'New') {
                    Ready to import
                  } @else if (user.outcome === 'AlreadyImported') {
                    Already imported
                  } @else {
                    Needs review: {{ describe(user.reasons) }}
                  }
                </td>
              </tr>
            } @empty {
              <tr>
                <td colspan="7">No directory accounts found.</td>
              </tr>
            }
          </tbody>
        </table>
      </div>
      <button type="button" [disabled]="busy() || selected().size === 0" (click)="import()">
        Import {{ selected().size }} selected
      </button>
      <p role="status" aria-live="polite">{{ message() }}</p>
    </section>
  `,
})
export class WorkerImport {
  private readonly http = inject(HttpClient);
  readonly term = signal('');
  readonly candidates = signal<WorkerCandidate[]>([]);
  readonly selected = signal(new Set<string>());
  readonly busy = signal(false);
  readonly message = signal('');

  constructor() {
    this.search();
  }

  displayName(user: WorkerCandidate) {
    return [user.givenName, user.surname].filter(Boolean).join(' ') || '(no name)';
  }

  describe(reasons: string[]) {
    return reasons.map((reason) => reviewReasons[reason] ?? reason).join('; ');
  }

  toggle(objectGuid: string, checked: boolean) {
    this.selected.update((current) => {
      const next = new Set(current);
      if (checked) next.add(objectGuid);
      else next.delete(objectGuid);
      return next;
    });
  }

  search(message = '') {
    const term = this.term().trim();
    this.busy.set(true);
    this.http
      .get<WorkerCandidate[]>('/api/workers/directory', { params: term ? { search: term } : {} })
      .subscribe({
        next: (candidates) => {
          this.candidates.set(candidates);
          this.selected.set(new Set());
          this.busy.set(false);
          this.message.set(message);
        },
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  import() {
    this.busy.set(true);
    this.message.set('Importing…');
    this.http
      .post<ImportResult[]>('/api/workers/import', { objectGuids: [...this.selected()] })
      .subscribe({
        next: (results) => {
          const created = results.filter((result) => result.outcome === 'Created').length;
          const skipped = results.length - created;
          this.search(
            `Imported ${created} worker${created === 1 ? '' : 's'} for HR verification.` +
              (skipped ? ` ${skipped} not imported; review the results.` : ''),
          );
        },
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  private failed(error: HttpErrorResponse) {
    this.busy.set(false);
    this.message.set(
      error.status === 503
        ? 'No directory is configured for import.'
        : error.status === 409
          ? 'Another change happened at the same time. Search again and retry.'
          : error.status === 400
            ? 'Check the search text or selection.'
            : 'Directory import unavailable. Check your permissions and connection.',
    );
  }
}
