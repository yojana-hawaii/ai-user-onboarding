import { Component, computed, inject, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';

interface Field {
  name: string;
  label: string;
  max?: number;
  required?: boolean;
  checkbox?: boolean;
}
interface Catalog {
  path: string;
  label: string;
  fields: Field[];
}
type Row = Record<string, string | boolean | number | null> & { id: number; isActive: boolean };
type Values = Record<string, string | boolean>;

export const catalogs: Catalog[] = [
  {
    path: 'locations',
    label: 'Locations',
    fields: [
      { name: 'siteCode', label: 'Site code', max: 20, required: true },
      { name: 'name', label: 'Name', max: 150, required: true },
      { name: 'address', label: 'Address', max: 300 },
      { name: 'phone', label: 'Phone', max: 30 },
    ],
  },
  {
    path: 'departments',
    label: 'Departments',
    fields: [
      { name: 'name', label: 'Name', max: 100, required: true },
      { name: 'ouPath', label: 'OU path', max: 500, required: true },
    ],
  },
  {
    path: 'job-titles',
    label: 'Job titles',
    fields: [
      { name: 'title', label: 'Title', max: 150, required: true },
      { name: 'ehrAccessDefault', label: 'EHR access by default', checkbox: true },
    ],
  },
  {
    path: 'specialties',
    label: 'Specialties',
    fields: [
      { name: 'name', label: 'Name', max: 150, required: true },
      { name: 'description', label: 'Description', max: 500 },
    ],
  },
];

@Component({
  selector: 'app-reference-data',
  styles: `
    .table-scroll {
      overflow-x: auto;
    }
  `,
  template: `
    <section>
      <h1>Reference data</h1>
      <p>Inactive entries stay on existing records but are hidden from new selections.</p>
      <div role="tablist" aria-label="Catalogs">
        @for (item of catalogs; track item.path) {
          <button
            type="button"
            role="tab"
            [attr.aria-selected]="item === catalog()"
            [disabled]="busy()"
            (click)="select(item)"
          >
            {{ item.label }}
          </button>
        }
      </div>

      <form (submit)="$event.preventDefault(); save()">
        <h2>{{ editing() === null ? 'Add' : 'Edit' }} {{ catalog().label.toLowerCase() }}</h2>
        @for (field of catalog().fields; track field.name) {
          <label [for]="'field-' + field.name">{{ field.label }}</label>
          @if (field.checkbox) {
            <input
              [id]="'field-' + field.name"
              type="checkbox"
              [checked]="values()[field.name] === true"
              (change)="set(field.name, $any($event.target).checked)"
            />
          } @else {
            <input
              [id]="'field-' + field.name"
              type="text"
              [attr.maxlength]="field.max"
              [required]="field.required === true"
              [value]="values()[field.name] ?? ''"
              (input)="set(field.name, $any($event.target).value)"
            />
          }
        }
        <button type="submit" [disabled]="busy()">Save</button>
        @if (editing() !== null) {
          <button type="button" [disabled]="busy()" (click)="reset()">Cancel</button>
        }
      </form>

      <label for="catalog-search">Search {{ catalog().label.toLowerCase() }}</label>
      <input
        id="catalog-search"
        type="search"
        [value]="search()"
        (input)="search.set($any($event.target).value)"
      />
      <div class="table-scroll">
        <table>
          <thead>
            <tr>
              @for (field of catalog().fields; track field.name) {
                <th scope="col">{{ field.label }}</th>
              }
              <th scope="col">Status</th>
              <th scope="col">Actions</th>
            </tr>
          </thead>
          <tbody>
            @for (row of visibleRows(); track row.id) {
              <tr>
                @for (field of catalog().fields; track field.name) {
                  <td>{{ field.checkbox ? (row[field.name] ? 'Yes' : 'No') : row[field.name] }}</td>
                }
                <td>{{ row.isActive ? 'Active' : 'Inactive' }}</td>
                <td>
                  <button type="button" [disabled]="busy()" (click)="edit(row)">Edit</button>
                  <button type="button" [disabled]="busy()" (click)="toggle(row)">
                    {{ row.isActive ? 'Deactivate' : 'Activate' }}
                  </button>
                </td>
              </tr>
            } @empty {
              <tr>
                <td [attr.colspan]="catalog().fields.length + 2">No entries found.</td>
              </tr>
            }
          </tbody>
        </table>
      </div>
      <p role="status" aria-live="polite">{{ message() }}</p>
    </section>
  `,
})
export class ReferenceData {
  private readonly http = inject(HttpClient);
  readonly catalogs = catalogs;
  readonly catalog = signal(catalogs[0]);
  readonly rows = signal<Row[]>([]);
  readonly search = signal('');
  readonly editing = signal<number | null>(null);
  readonly values = signal<Values>({});
  readonly busy = signal(false);
  readonly message = signal('');
  readonly visibleRows = computed(() => {
    const term = this.search().trim().toLowerCase();
    return this.rows().filter(
      (row) =>
        !term ||
        this.catalog().fields.some((field) =>
          String(row[field.name] ?? '')
            .toLowerCase()
            .includes(term),
        ),
    );
  });

  constructor() {
    this.load();
  }

  select(catalog: Catalog) {
    this.catalog.set(catalog);
    this.search.set('');
    this.message.set('');
    this.reset();
    this.load();
  }

  set(name: string, value: string | boolean) {
    this.values.update((values) => ({ ...values, [name]: value }));
  }

  reset() {
    this.editing.set(null);
    this.values.set({});
  }

  edit(row: Row) {
    this.editing.set(row.id);
    this.values.set(
      Object.fromEntries(
        this.catalog().fields.map((field) => [
          field.name,
          field.checkbox ? row[field.name] === true : String(row[field.name] ?? ''),
        ]),
      ),
    );
    this.message.set('');
  }

  save() {
    const body: Record<string, string | boolean | null> = {};
    for (const field of this.catalog().fields) {
      const value = this.values()[field.name];
      if (field.checkbox) {
        body[field.name] = value === true;
        continue;
      }
      const text = typeof value === 'string' ? value.trim() : '';
      if (field.required && !text) {
        this.message.set(field.label + ' is required.');
        return;
      }
      body[field.name] = text || null;
    }
    const id = this.editing();
    const url = '/api/admin/' + this.catalog().path;
    this.busy.set(true);
    this.message.set('Saving…');
    (id === null ? this.http.post(url, body) : this.http.put(url + '/' + id, body)).subscribe({
      next: () => {
        this.reset();
        this.load('Saved.');
      },
      error: (error: HttpErrorResponse) => this.failed(error),
    });
  }

  toggle(row: Row) {
    this.busy.set(true);
    const action = row.isActive ? 'deactivate' : 'activate';
    this.http.patch(`/api/admin/${this.catalog().path}/${row.id}/${action}`, null).subscribe({
      next: () => this.load(row.isActive ? 'Deactivated.' : 'Activated.'),
      error: (error: HttpErrorResponse) => this.failed(error),
    });
  }

  private load(message = '') {
    const path = this.catalog().path;
    this.rows.set([]);
    this.busy.set(true);
    this.http.get<Row[]>('/api/admin/' + path, { params: { includeInactive: true } }).subscribe({
      next: (rows) => {
        // Ignore a response for a catalog the user has already left.
        if (path !== this.catalog().path) return;
        this.rows.set(rows);
        this.message.set(message);
        this.busy.set(false);
      },
      error: (error: HttpErrorResponse) => {
        if (path === this.catalog().path) this.failed(error);
      },
    });
  }

  private failed(error: HttpErrorResponse) {
    this.busy.set(false);
    this.message.set(
      error.status === 400
        ? 'Check the required fields, length limits and surrounding spaces.'
        : error.status === 409 && error.error?.type === 'urn:dahub:lookup:duplicate-key'
          ? 'That entry already exists, including among inactive entries.'
          : error.status === 409 && error.error?.type === 'urn:dahub:lookup:concurrent-change'
            ? 'The catalog changed while you were editing. Reload the list and try again.'
            : error.status === 404
              ? 'That entry no longer exists. Reload the list.'
              : 'Reference data unavailable. Check your permissions and connection.',
    );
  }
}
