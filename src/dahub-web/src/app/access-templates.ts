import { Component, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Subject, catchError, forkJoin, map, of, switchMap } from 'rxjs';

export const groupTypes = ['AD_Security', 'AD_Distribution', 'Entra_Group'] as const;
type GroupType = (typeof groupTypes)[number];
type Criterion = 'departmentId' | 'locationId' | 'jobTitleId' | 'specialtyId';

export interface TemplateGroup {
  id: number;
  groupType: GroupType;
  groupName: string;
  groupIdentifier: string;
  isRequired: boolean;
}
export interface AccessTemplate {
  id: number;
  name: string;
  description: string | null;
  departmentId: number | null;
  locationId: number | null;
  jobTitleId: number | null;
  specialtyId: number | null;
  m365LicenseSku: string;
  ehrAccessRequired: boolean;
  version: number;
  isActive: boolean;
  groups: TemplateGroup[];
}
interface Reference {
  id: number;
  name: string;
}
interface TemplateResult {
  template: AccessTemplate;
  overlaps: Reference[];
}
interface ImportResult {
  imported: { line: number; id: number; name: string; overlaps: Reference[] }[];
  rejected: { line: number; message: string }[];
}
/** TPL-08 preview: the TPL-05/06 result for a hypothetical profile. */
export interface PreviewResult {
  templates: {
    id: number;
    name: string;
    m365LicenseSku: string;
    ehrAccessRequired: boolean;
    matchedOn: string;
  }[];
  groups: {
    groupType: string;
    groupName: string;
    groupIdentifier: string;
    isRequired: boolean;
    templateIds: number[];
  }[];
  m365LicenseSku: string | null;
  candidateLicenseSkus: string[];
  licenseRequiresReview: boolean;
  ehrAccessRequired: boolean;
}
interface Option {
  id: number;
  label: string;
  isActive: boolean;
}
type LookupRow = Record<string, string | number | boolean | null> & {
  id: number;
  isActive: boolean;
};
export interface GroupRow {
  id: number | null;
  groupType: GroupType;
  groupName: string;
  groupIdentifier: string;
  isRequired: boolean;
  /** A saved required assignment: it cannot be removed, retyped, repointed or made optional. */
  locked: boolean;
}
export interface Form {
  name: string;
  description: string;
  departmentId: string;
  locationId: string;
  jobTitleId: string;
  specialtyId: string;
  m365LicenseSku: string;
  ehrAccessRequired: boolean;
  groups: GroupRow[];
}

export const criteria: {
  key: Criterion;
  label: string;
  path: string;
  text: (row: LookupRow) => string;
}[] = [
  {
    key: 'departmentId',
    label: 'Department',
    path: 'departments',
    text: (row) => String(row['name']),
  },
  {
    key: 'locationId',
    label: 'Location',
    path: 'locations',
    text: (row) => `${row['siteCode']} · ${row['name']}`,
  },
  {
    key: 'jobTitleId',
    label: 'Job title',
    path: 'job-titles',
    text: (row) => String(row['title']),
  },
  {
    key: 'specialtyId',
    label: 'Specialty',
    path: 'specialties',
    text: (row) => String(row['name']),
  },
];

const api = '/api/admin/access-templates';
const emptyForm = (): Form => ({
  name: '',
  description: '',
  departmentId: '',
  locationId: '',
  jobTitleId: '',
  specialtyId: '',
  m365LicenseSku: '',
  ehrAccessRequired: false,
  groups: [],
});

@Component({
  selector: 'app-access-templates',
  styles: `
    .table-scroll {
      overflow-x: auto;
    }
    fieldset {
      min-width: 0;
    }
  `,
  template: `
    <section>
      <h1>Access templates</h1>
      <p>
        Templates add groups, a Microsoft 365 license and EHR access to employees whose department,
        location, job title and specialty match. An empty criterion matches every value.
      </p>

      <form (submit)="$event.preventDefault(); save()">
        <h2>
          {{
            editing() === null
              ? 'Add template'
              : 'Edit template (version ' + editing()!.version + ')'
          }}
        </h2>
        <label for="template-name">Name</label>
        <input
          id="template-name"
          type="text"
          maxlength="150"
          required
          [value]="form().name"
          (input)="set('name', $any($event.target).value)"
        />
        <label for="template-description">Description</label>
        <input
          id="template-description"
          type="text"
          maxlength="500"
          [value]="form().description"
          (input)="set('description', $any($event.target).value)"
        />
        @for (criterion of criteria; track criterion.key) {
          <label [for]="'template-' + criterion.key">{{ criterion.label }}</label>
          <select
            [id]="'template-' + criterion.key"
            (change)="set(criterion.key, $any($event.target).value)"
          >
            <option value="" [selected]="form()[criterion.key] === ''">
              Any {{ criterion.label.toLowerCase() }}
            </option>
            @for (option of options()[criterion.key]; track option.id) {
              <option
                [value]="'' + option.id"
                [selected]="form()[criterion.key] === '' + option.id"
                [disabled]="!option.isActive && stored(criterion.key) !== option.id"
              >
                {{ option.label }}{{ option.isActive ? '' : ' (inactive)' }}
              </option>
            }
          </select>
        }
        <label for="template-sku">Microsoft 365 license SKU</label>
        <input
          id="template-sku"
          type="text"
          maxlength="100"
          required
          [value]="form().m365LicenseSku"
          (input)="set('m365LicenseSku', $any($event.target).value)"
        />
        <label for="template-ehr">EHR access required</label>
        <input
          id="template-ehr"
          type="checkbox"
          [checked]="form().ehrAccessRequired"
          (change)="set('ehrAccessRequired', $any($event.target).checked)"
        />

        <fieldset>
          <legend>Groups</legend>
          <p>Required groups stay on the template once saved.</p>
          @for (group of form().groups; track $index; let i = $index) {
            <div role="group" [attr.aria-label]="'Group ' + (i + 1)">
              <label [for]="'group-type-' + i">Type</label>
              <select
                [id]="'group-type-' + i"
                [disabled]="group.locked"
                (change)="setGroup(i, 'groupType', $any($event.target).value)"
              >
                @for (type of groupTypes; track type) {
                  <option [value]="type" [selected]="group.groupType === type">{{ type }}</option>
                }
              </select>
              <label [for]="'group-name-' + i">Group name</label>
              <input
                [id]="'group-name-' + i"
                type="text"
                maxlength="300"
                [value]="group.groupName"
                (input)="setGroup(i, 'groupName', $any($event.target).value)"
              />
              <label [for]="'group-identifier-' + i">Group identifier</label>
              <input
                [id]="'group-identifier-' + i"
                type="text"
                maxlength="500"
                [disabled]="group.locked"
                [value]="group.groupIdentifier"
                (input)="setGroup(i, 'groupIdentifier', $any($event.target).value)"
              />
              <label [for]="'group-required-' + i">Required</label>
              <input
                [id]="'group-required-' + i"
                type="checkbox"
                [disabled]="group.locked"
                [checked]="group.isRequired"
                (change)="setGroup(i, 'isRequired', $any($event.target).checked)"
              />
              @if (group.locked) {
                <span>Required group — cannot be removed</span>
              } @else {
                <button type="button" [disabled]="busy()" (click)="removeGroup(i)">
                  Remove group {{ i + 1 }}
                </button>
              }
            </div>
          }
          <button type="button" [disabled]="busy()" (click)="addGroup()">Add group</button>
        </fieldset>

        <button type="submit" [disabled]="busy()">Save</button>
        @if (editing() !== null) {
          <button type="button" [disabled]="busy()" (click)="reset()">Cancel</button>
        }
      </form>

      <h2>Preview matching</h2>
      <p>
        Choose a hypothetical employee profile to see which active templates apply and the combined
        access. A field left empty matches only templates without that criterion.
      </p>
      @for (criterion of criteria; track criterion.key) {
        <label [for]="'preview-' + criterion.key"
          >Preview {{ criterion.label.toLowerCase() }}</label
        >
        <select
          [id]="'preview-' + criterion.key"
          (change)="setPreview(criterion.key, $any($event.target).value)"
        >
          <option value="" [selected]="previewProfile()[criterion.key] === ''">
            No {{ criterion.label.toLowerCase() }}
          </option>
          @for (option of activeOptions(criterion.key); track option.id) {
            <option
              [value]="'' + option.id"
              [selected]="previewProfile()[criterion.key] === '' + option.id"
            >
              {{ option.label }}
            </option>
          }
        </select>
      }
      <p aria-live="polite">{{ previewMessage() }}</p>
      @if (preview(); as result) {
        @if (result.templates.length) {
          <ul aria-label="Matched templates">
            @for (match of result.templates; track match.id) {
              <li>
                <strong>{{ match.name }}</strong> — {{ match.matchedOn }} · {{ match.m365LicenseSku
                }}{{ match.ehrAccessRequired ? ' · EHR access' : '' }}
              </li>
            }
          </ul>
          <p>
            Microsoft 365 license:
            {{
              result.m365LicenseSku ??
                'IT review required (' + result.candidateLicenseSkus.join(', ') + ')'
            }}
          </p>
          <p>EHR access: {{ result.ehrAccessRequired ? 'Required' : 'Not required' }}</p>
          <ul aria-label="Combined groups">
            @for (group of result.groups; track group.groupType + ':' + group.groupIdentifier) {
              <li>
                {{ group.groupType }}: {{ group.groupName }} ({{ group.groupIdentifier }})
                {{ group.isRequired ? '· required' : '' }}
              </li>
            } @empty {
              <li>No groups.</li>
            }
          </ul>
        } @else {
          <p>No active templates match this profile.</p>
        }
      }

      <h2>Import and export</h2>
      <p>CSV rows create new version 1 templates. Invalid rows are reported and skipped.</p>
      <button type="button" [disabled]="busy()" (click)="exportCsv()">Export CSV</button>
      <label for="template-import">Import templates (CSV, up to 512 KiB)</label>
      <input
        id="template-import"
        type="file"
        accept=".csv,text/csv"
        [disabled]="busy()"
        (change)="importCsv($event)"
      />
      @if (rejected().length) {
        <ul aria-label="Rejected rows">
          @for (row of rejected(); track row.line) {
            <li>Line {{ row.line }}: {{ row.message }}</li>
          }
        </ul>
      }

      <label for="template-search">Search templates</label>
      <input
        id="template-search"
        type="search"
        [value]="search()"
        (input)="search.set($any($event.target).value)"
      />
      <div class="table-scroll">
        <table>
          <thead>
            <tr>
              <th scope="col">Name</th>
              <th scope="col">Criteria</th>
              <th scope="col">License</th>
              <th scope="col">EHR</th>
              <th scope="col">Groups</th>
              <th scope="col">Version</th>
              <th scope="col">Status</th>
              <th scope="col">Actions</th>
            </tr>
          </thead>
          <tbody>
            @for (row of visibleTemplates(); track row.id) {
              <tr>
                <td>{{ row.name }}</td>
                <td>{{ describe(row) }}</td>
                <td>{{ row.m365LicenseSku }}</td>
                <td>{{ row.ehrAccessRequired ? 'Yes' : 'No' }}</td>
                <td>
                  {{ row.groups.length }}
                  @if (requiredCount(row)) {
                    ({{ requiredCount(row) }} required)
                  }
                </td>
                <td>{{ row.version }}</td>
                <td>{{ row.isActive ? 'Active' : 'Inactive' }}</td>
                <td>
                  <button type="button" [disabled]="busy()" (click)="edit(row)">Edit</button>
                  <button type="button" [disabled]="busy()" (click)="clone(row)">Clone</button>
                  <button type="button" [disabled]="busy()" (click)="toggle(row)">
                    {{ row.isActive ? 'Deactivate' : 'Activate' }}
                  </button>
                </td>
              </tr>
            } @empty {
              <tr>
                <td colspan="8">No templates found.</td>
              </tr>
            }
          </tbody>
        </table>
      </div>
      <p role="status" aria-live="polite">{{ message() }}</p>
      @if (warning()) {
        <p role="note">{{ warning() }}</p>
      }
    </section>
  `,
})
export class AccessTemplates {
  private readonly http = inject(HttpClient);
  readonly criteria = criteria;
  readonly groupTypes = groupTypes;
  readonly templates = signal<AccessTemplate[]>([]);
  readonly options = signal<Record<Criterion, Option[]>>({
    departmentId: [],
    locationId: [],
    jobTitleId: [],
    specialtyId: [],
  });
  readonly form = signal<Form>(emptyForm());
  readonly editing = signal<AccessTemplate | null>(null);
  readonly search = signal('');
  readonly busy = signal(false);
  readonly message = signal('');
  readonly warning = signal('');
  readonly rejected = signal<ImportResult['rejected']>([]);
  readonly previewProfile = signal<Record<Criterion, string>>({
    departmentId: '',
    locationId: '',
    jobTitleId: '',
    specialtyId: '',
  });
  readonly preview = signal<PreviewResult | null>(null);
  readonly previewMessage = signal('');
  private readonly previewRequests = new Subject<Record<Criterion, number | null>>();
  readonly visibleTemplates = computed(() => {
    const term = this.search().trim().toLowerCase();
    return this.templates().filter(
      (row) =>
        !term ||
        [row.name, row.description ?? '', row.m365LicenseSku, this.describe(row)].some((text) =>
          text.toLowerCase().includes(term),
        ),
    );
  });

  constructor() {
    // switchMap drops a slower earlier response so the result always reflects the latest profile.
    this.previewRequests
      .pipe(
        switchMap((body) =>
          this.http.post<PreviewResult>(`${api}/preview`, body).pipe(
            map((result) => ({ result, error: null })),
            catchError((error: HttpErrorResponse) => of({ result: null, error })),
          ),
        ),
        takeUntilDestroyed(),
      )
      .subscribe(({ result, error }) => {
        this.preview.set(result);
        const detail = (error?.error as { detail?: string } | null)?.detail;
        this.previewMessage.set(
          error === null
            ? ''
            : error.status === 400 && detail
              ? detail
              : 'Preview unavailable. Check your permissions and connection.',
        );
      });
    this.busy.set(true);
    forkJoin(
      criteria.map((criterion) =>
        this.http.get<LookupRow[]>('/api/admin/' + criterion.path, {
          params: { includeInactive: true },
        }),
      ),
    ).subscribe({
      next: (catalogs) => {
        const options = { ...this.options() };
        criteria.forEach((criterion, index) => {
          options[criterion.key] = catalogs[index]
            .map((row) => ({ id: row.id, label: criterion.text(row), isActive: row.isActive }))
            .sort((a, b) => a.label.localeCompare(b.label));
        });
        this.options.set(options);
        this.load();
      },
      error: (error: HttpErrorResponse) => this.failed(error),
    });
  }

  set<K extends keyof Form>(name: K, value: Form[K]) {
    this.form.update((form) => ({ ...form, [name]: value }));
  }

  setGroup<K extends keyof GroupRow>(index: number, name: K, value: GroupRow[K]) {
    this.form.update((form) => ({
      ...form,
      groups: form.groups.map((group, i) => (i === index ? { ...group, [name]: value } : group)),
    }));
  }

  addGroup() {
    this.set('groups', [
      ...this.form().groups,
      {
        id: null,
        groupType: 'AD_Security',
        groupName: '',
        groupIdentifier: '',
        isRequired: false,
        locked: false,
      },
    ]);
  }

  removeGroup(index: number) {
    if (this.form().groups[index]?.locked) return;
    this.set(
      'groups',
      this.form().groups.filter((_, i) => i !== index),
    );
  }

  activeOptions(key: Criterion) {
    return this.options()[key].filter((option) => option.isActive);
  }

  setPreview(key: Criterion, value: string) {
    this.previewProfile.update((profile) => ({ ...profile, [key]: value }));
    const profile = this.previewProfile();
    const id = (text: string) => (text === '' ? null : Number(text));
    this.previewMessage.set('Updating preview…');
    this.previewRequests.next({
      departmentId: id(profile.departmentId),
      locationId: id(profile.locationId),
      jobTitleId: id(profile.jobTitleId),
      specialtyId: id(profile.specialtyId),
    });
  }

  stored(key: Criterion) {
    return this.editing()?.[key] ?? null;
  }

  describe(row: AccessTemplate) {
    const parts = criteria
      .filter((criterion) => row[criterion.key] !== null)
      .map((criterion) => {
        const option = this.options()[criterion.key].find((item) => item.id === row[criterion.key]);
        return `${criterion.label}: ${option?.label ?? '#' + row[criterion.key]}`;
      });
    return parts.length ? parts.join('; ') : 'Everyone';
  }

  requiredCount(row: AccessTemplate) {
    return row.groups.filter((group) => group.isRequired).length;
  }

  reset() {
    this.editing.set(null);
    this.form.set(emptyForm());
  }

  edit(row: AccessTemplate) {
    this.editing.set(row);
    this.form.set({
      name: row.name,
      description: row.description ?? '',
      departmentId: row.departmentId === null ? '' : String(row.departmentId),
      locationId: row.locationId === null ? '' : String(row.locationId),
      jobTitleId: row.jobTitleId === null ? '' : String(row.jobTitleId),
      specialtyId: row.specialtyId === null ? '' : String(row.specialtyId),
      m365LicenseSku: row.m365LicenseSku,
      ehrAccessRequired: row.ehrAccessRequired,
      groups: row.groups.map((group) => ({ ...group, locked: group.isRequired })),
    });
    this.message.set('');
    this.warning.set('');
  }

  save() {
    const form = this.form();
    const name = form.name.trim();
    const sku = form.m365LicenseSku.trim();
    if (!name || !sku) {
      this.message.set('Name and Microsoft 365 license SKU are required.');
      return;
    }
    if (form.groups.some((group) => !group.groupName.trim() || !group.groupIdentifier.trim())) {
      this.message.set('Each group needs a name and an identifier.');
      return;
    }
    const editing = this.editing();
    const id = (value: string) => (value === '' ? null : Number(value));
    const body = {
      name,
      description: form.description.trim() || null,
      departmentId: id(form.departmentId),
      locationId: id(form.locationId),
      jobTitleId: id(form.jobTitleId),
      specialtyId: id(form.specialtyId),
      m365LicenseSku: sku,
      ehrAccessRequired: form.ehrAccessRequired,
      groups: form.groups.map((group) => ({
        id: group.id,
        groupType: group.groupType,
        groupName: group.groupName.trim(),
        groupIdentifier: group.groupIdentifier.trim(),
        isRequired: group.isRequired,
      })),
      version: editing?.version ?? null,
    };
    this.start('Saving…');
    (editing === null
      ? this.http.post<TemplateResult>(api, body)
      : this.http.put<TemplateResult>(`${api}/${editing.id}`, body)
    ).subscribe({
      next: (result) => {
        this.reset();
        this.load('Saved.', result.overlaps);
      },
      error: (error: HttpErrorResponse) => this.failed(error),
    });
  }

  clone(row: AccessTemplate) {
    this.start('Cloning…');
    this.http.post<TemplateResult>(`${api}/${row.id}/clone`, null).subscribe({
      next: (result) => {
        this.load(`Cloned as "${result.template.name}". Adjust its criteria, then activate it.`);
        this.edit(result.template);
      },
      error: (error: HttpErrorResponse) => this.failed(error),
    });
  }

  toggle(row: AccessTemplate) {
    const action = row.isActive ? 'deactivate' : 'activate';
    this.start(row.isActive ? 'Deactivating…' : 'Activating…');
    this.http.patch<TemplateResult>(`${api}/${row.id}/${action}`, null).subscribe({
      next: (result) => this.load(row.isActive ? 'Deactivated.' : 'Activated.', result.overlaps),
      error: (error: HttpErrorResponse) => this.failed(error),
    });
  }

  exportCsv() {
    this.start('Preparing export…');
    this.http
      .get(`${api}/export`, { params: { includeInactive: true }, responseType: 'blob' })
      .subscribe({
        next: (file) => {
          const url = URL.createObjectURL(file);
          const link = document.createElement('a');
          link.href = url;
          link.download = 'access-templates.csv';
          link.click();
          URL.revokeObjectURL(url);
          this.busy.set(false);
          this.message.set('Export ready.');
        },
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  async importCsv(event: Event) {
    const input = event.target as HTMLInputElement;
    const file = input.files?.[0];
    input.value = '';
    if (!file) return;
    this.rejected.set([]);
    if (file.size > 524288) {
      this.message.set('Choose a file no larger than 512 KiB.');
      return;
    }
    let text: string;
    try {
      text = new TextDecoder('utf-8', { fatal: true }).decode(await file.arrayBuffer());
    } catch {
      this.message.set('Unable to read UTF-8 CSV. Choose the file again.');
      return;
    }
    this.start('Importing…');
    this.http
      .post<ImportResult>(`${api}/import`, text, { headers: { 'Content-Type': 'text/csv' } })
      .subscribe({
        next: (result) => {
          this.rejected.set(result.rejected);
          this.load(
            `Imported ${result.imported.length} templates; ${result.rejected.length} rows rejected.`,
            result.imported.flatMap((row) => row.overlaps),
          );
        },
        error: (error: HttpErrorResponse) => this.failed(error),
      });
  }

  private start(message: string) {
    this.busy.set(true);
    this.message.set(message);
    this.warning.set('');
  }

  private load(message = '', overlaps: Reference[] = []) {
    this.busy.set(true);
    this.http.get<AccessTemplate[]>(api, { params: { includeInactive: true } }).subscribe({
      next: (rows) => {
        this.templates.set(rows);
        this.message.set(message);
        const names = [...new Set(overlaps.map((item) => item.name))];
        this.warning.set(
          names.length
            ? `Partial overlap with ${names.join(', ')}. Employees who match more than one template receive the combined access.`
            : '',
        );
        this.busy.set(false);
      },
      error: (error: HttpErrorResponse) => this.failed(error),
    });
  }

  private failed(error: HttpErrorResponse) {
    this.busy.set(false);
    const problem = error.error as {
      type?: string;
      detail?: string;
      conflictingTemplate?: Reference;
    } | null;
    const type = problem?.type ?? '';
    this.message.set(
      type === 'urn:dahub:template:duplicate-criteria' && problem?.conflictingTemplate
        ? `Active template "${problem.conflictingTemplate.name}" already uses these criteria. ` +
            'Change the criteria or deactivate that template first.'
        : type === 'urn:dahub:template:duplicate-name'
          ? 'A template with this name already exists, including among inactive templates.'
          : type === 'urn:dahub:template:stale-version'
            ? 'This template changed since you opened it. Reload the list and edit it again.'
            : type === 'urn:dahub:template:concurrent-change'
              ? 'Templates changed while you were saving. Reload the list and try again.'
              : type === 'urn:dahub:template:required-group'
                ? 'Required groups cannot be removed, retyped, repointed or made optional.'
                : error.status === 400 && problem?.detail
                  ? problem.detail
                  : error.status === 404
                    ? 'That template no longer exists. Reload the list.'
                    : 'Access templates unavailable. Check your permissions and connection.',
    );
  }
}
