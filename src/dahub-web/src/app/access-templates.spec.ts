import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AccessTemplate, AccessTemplates } from './access-templates';

const listUrl = '/api/admin/access-templates?includeInactive=true';
const medical: AccessTemplate = {
  id: 1,
  name: 'Synthetic medical',
  description: null,
  departmentId: 1,
  locationId: null,
  jobTitleId: null,
  specialtyId: null,
  m365LicenseSku: 'synthetic-e3',
  ehrAccessRequired: true,
  version: 2,
  isActive: true,
  groups: [
    {
      id: 10,
      groupType: 'AD_Security',
      groupName: 'Required group',
      groupIdentifier: 'required',
      isRequired: true,
    },
    {
      id: 11,
      groupType: 'Entra_Group',
      groupName: 'Optional group',
      groupIdentifier: 'optional',
      isRequired: false,
    },
  ],
};

function setup(templates: AccessTemplate[] = [medical]) {
  TestBed.configureTestingModule({
    imports: [AccessTemplates],
    providers: [provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(AccessTemplates);
  const http = TestBed.inject(HttpTestingController);
  http.expectOne('/api/admin/departments?includeInactive=true').flush([
    { id: 1, name: 'Synthetic medical', isActive: true },
    { id: 3, name: 'Retired department', isActive: false },
  ]);
  http
    .expectOne('/api/admin/locations?includeInactive=true')
    .flush([{ id: 1, siteCode: 'SYN-1', name: 'Synthetic clinic', isActive: true }]);
  http
    .expectOne('/api/admin/job-titles?includeInactive=true')
    .flush([{ id: 1, title: 'Synthetic nurse', isActive: true }]);
  http
    .expectOne('/api/admin/specialties?includeInactive=true')
    .flush([{ id: 1, name: 'Synthetic pediatrics', isActive: true }]);
  http.expectOne(listUrl).flush(templates);
  fixture.detectChanges();
  return {
    fixture,
    page: fixture.componentInstance,
    http,
    element: fixture.nativeElement as HTMLElement,
  };
}

afterEach(() => vi.restoreAllMocks());

describe('Access template administration', () => {
  it('lists templates with criteria labels, required groups and search', () => {
    const { fixture, page, element, http } = setup([
      medical,
      { ...medical, id: 2, name: 'Everyone', departmentId: null, groups: [], isActive: false },
      { ...medical, id: 3, name: 'Unknown lookup', departmentId: 99, groups: [] },
    ]);
    expect(element.querySelectorAll('tbody tr')).toHaveLength(3);
    expect(element.textContent).toContain('Department: Synthetic medical');
    expect(element.textContent).toContain('Everyone');
    expect(element.textContent).toContain('(1 required)');
    expect(element.textContent).toContain('Department: #99');
    expect(element.textContent).toContain('Inactive');
    expect(page.options().locationId[0].label).toBe('SYN-1 · Synthetic clinic');
    page.search.set('clinic');
    fixture.detectChanges();
    expect(element.textContent).toContain('No templates found.');
    page.search.set('EVERYONE');
    fixture.detectChanges();
    expect(element.querySelectorAll('tbody tr')).toHaveLength(1);
    http.verify();
  });

  it('creates a template with groups and shows partial overlap warnings', () => {
    const { fixture, page, element, http } = setup([]);
    page.save();
    expect(page.message()).toBe('Name and Microsoft 365 license SKU are required.');
    page.set('name', ' Synthetic nurses ');
    page.set('m365LicenseSku', 'synthetic-e3');
    page.set('departmentId', '1');
    page.set('description', '  ');
    page.set('ehrAccessRequired', true);
    page.addGroup();
    page.save();
    expect(page.message()).toBe('Each group needs a name and an identifier.');
    page.setGroup(0, 'groupName', 'Nurses');
    page.setGroup(0, 'groupIdentifier', ' nurses ');
    page.setGroup(0, 'isRequired', true);
    page.setGroup(0, 'groupType', 'Entra_Group');
    page.addGroup();
    page.removeGroup(1);
    fixture.detectChanges();
    expect(element.querySelectorAll('[role="group"]')).toHaveLength(1);
    page.save();
    const create = http.expectOne('/api/admin/access-templates');
    expect(create.request.method).toBe('POST');
    expect(create.request.body).toEqual({
      name: 'Synthetic nurses',
      description: null,
      departmentId: 1,
      locationId: null,
      jobTitleId: null,
      specialtyId: null,
      m365LicenseSku: 'synthetic-e3',
      ehrAccessRequired: true,
      groups: [
        {
          id: null,
          groupType: 'Entra_Group',
          groupName: 'Nurses',
          groupIdentifier: 'nurses',
          isRequired: true,
        },
      ],
      version: null,
    });
    create.flush({ template: { ...medical, id: 5 }, overlaps: [{ id: 2, name: 'Everyone' }] });
    http.expectOne(listUrl).flush([medical]);
    expect(page.message()).toBe('Saved.');
    expect(page.warning()).toContain('Partial overlap with Everyone');
    expect(page.form().groups).toEqual([]);
    expect(page.busy()).toBe(false);
    http.verify();
  });

  it('edits with the stored version and locks saved required groups', () => {
    const { fixture, page, element, http } = setup();
    page.edit(medical);
    fixture.detectChanges();
    expect(page.form().departmentId).toBe('1');
    expect(page.form().groups[0].locked).toBe(true);
    expect(element.textContent).toContain('Edit template (version 2)');
    expect(element.textContent).toContain('Required group — cannot be removed');
    const identifier = element.querySelector<HTMLInputElement>('#group-identifier-0')!;
    expect(identifier.disabled).toBe(true);
    page.removeGroup(0);
    expect(page.form().groups).toHaveLength(2);
    page.removeGroup(1);
    page.set('locationId', '1');
    page.save();
    const update = http.expectOne('/api/admin/access-templates/1');
    expect(update.request.method).toBe('PUT');
    expect(update.request.body.version).toBe(2);
    expect(update.request.body.locationId).toBe(1);
    expect(update.request.body.groups).toEqual([
      {
        id: 10,
        groupType: 'AD_Security',
        groupName: 'Required group',
        groupIdentifier: 'required',
        isRequired: true,
      },
    ]);
    update.flush({ template: { ...medical, version: 3 }, overlaps: [] });
    http.expectOne(listUrl).flush([{ ...medical, version: 3 }]);
    expect(page.editing()).toBe(null);
    expect(page.warning()).toBe('');
    page.edit(medical);
    page.reset();
    expect(page.form().name).toBe('');
    http.verify();
  });

  it.each([
    [
      {
        type: 'urn:dahub:template:duplicate-criteria',
        conflictingTemplate: { id: 2, name: 'Everyone' },
      },
      409,
      'Active template "Everyone" already uses these criteria.',
    ],
    [
      { type: 'urn:dahub:template:duplicate-name' },
      409,
      'A template with this name already exists',
    ],
    [{ type: 'urn:dahub:template:stale-version' }, 409, 'changed since you opened it'],
    [
      { type: 'urn:dahub:template:concurrent-change' },
      409,
      'Templates changed while you were saving',
    ],
    [{ type: 'urn:dahub:template:required-group' }, 400, 'Required groups cannot be removed'],
    [
      { type: 'urn:dahub:template:invalid', detail: 'Choose an active location.' },
      400,
      'Choose an active location.',
    ],
    [null, 404, 'That template no longer exists'],
    [null, 500, 'Access templates unavailable'],
  ])('explains save failure %#', (problem, status, expected) => {
    const { page, http } = setup();
    page.edit(medical);
    page.save();
    http
      .expectOne('/api/admin/access-templates/1')
      .flush(problem, { status, statusText: 'Failure' });
    expect(page.message()).toContain(expected);
    expect(page.busy()).toBe(false);
    http.verify();
  });

  it('clones into an editable inactive copy and toggles active state with warnings', () => {
    const { page, http } = setup();
    page.clone(medical);
    const clone = http.expectOne('/api/admin/access-templates/1/clone');
    expect(clone.request.method).toBe('POST');
    const copy = {
      ...medical,
      id: 7,
      name: 'Synthetic medical (copy)',
      version: 1,
      isActive: false,
    };
    clone.flush({ template: copy, overlaps: [{ id: 1, name: 'Synthetic medical' }] });
    http.expectOne(listUrl).flush([medical, copy]);
    expect(page.editing()?.id).toBe(7);
    expect(page.message()).toContain('Cloned as "Synthetic medical (copy)"');

    page.toggle(copy);
    const activate = http.expectOne('/api/admin/access-templates/7/activate');
    expect(activate.request.method).toBe('PATCH');
    activate.flush(
      {
        type: 'urn:dahub:template:duplicate-criteria',
        conflictingTemplate: { id: 1, name: 'Synthetic medical' },
      },
      { status: 409, statusText: 'Conflict' },
    );
    expect(page.message()).toContain('"Synthetic medical" already uses these criteria');

    page.toggle(medical);
    http
      .expectOne('/api/admin/access-templates/1/deactivate')
      .flush({ template: { ...medical, isActive: false }, overlaps: [] });
    http.expectOne(listUrl).flush([{ ...medical, isActive: false }, copy]);
    expect(page.message()).toBe('Deactivated.');
    page.toggle(copy);
    http
      .expectOne('/api/admin/access-templates/7/activate')
      .flush({ template: { ...copy, isActive: true }, overlaps: [{ id: 3, name: 'Everyone' }] });
    http.expectOne(listUrl).flush([{ ...copy, isActive: true }]);
    expect(page.message()).toBe('Activated.');
    expect(page.warning()).toContain('Everyone');
    http.verify();
  });

  it('exports CSV as a download', () => {
    const { page, http } = setup();
    const create = vi.fn(() => 'blob:synthetic');
    const revoke = vi.fn();
    Object.assign(URL, { createObjectURL: create, revokeObjectURL: revoke });
    const click = vi
      .spyOn(HTMLAnchorElement.prototype, 'click')
      .mockImplementation(() => undefined);
    page.exportCsv();
    const request = http.expectOne('/api/admin/access-templates/export?includeInactive=true');
    expect(request.request.responseType).toBe('blob');
    request.flush(new Blob(['Name\r\n'], { type: 'text/csv' }));
    expect(create).toHaveBeenCalledOnce();
    expect(click).toHaveBeenCalledOnce();
    expect(revoke).toHaveBeenCalledWith('blob:synthetic');
    expect(page.message()).toBe('Export ready.');
    page.exportCsv();
    http
      .expectOne('/api/admin/access-templates/export?includeInactive=true')
      .flush(null, { status: 403, statusText: 'Forbidden' });
    expect(page.message()).toContain('unavailable');
    http.verify();
  });

  it('imports CSV text and lists rejected rows', async () => {
    const { fixture, page, element, http } = setup();
    const event = (file?: File) => {
      const input = document.createElement('input');
      Object.defineProperty(input, 'files', { value: file ? [file] : [] });
      return { target: input } as unknown as Event;
    };
    await page.importCsv(event());
    await page.importCsv(event(new File(['x'.repeat(524289)], 'large.csv')));
    expect(page.message()).toBe('Choose a file no larger than 512 KiB.');
    await page.importCsv(event(new File([new Uint8Array([0xc3, 0x28])], 'bad.csv')));
    expect(page.message()).toBe('Unable to read UTF-8 CSV. Choose the file again.');

    await page.importCsv(event(new File(['Name\r\nA'], 'templates.csv')));
    const request = http.expectOne('/api/admin/access-templates/import');
    expect(request.request.body).toBe('Name\r\nA');
    expect(request.request.headers.get('Content-Type')).toBe('text/csv');
    request.flush({
      imported: [{ line: 2, id: 9, name: 'A', overlaps: [{ id: 1, name: 'Synthetic medical' }] }],
      rejected: [{ line: 3, message: 'Department missing' }],
    });
    http.expectOne(listUrl).flush([medical]);
    fixture.detectChanges();
    expect(page.message()).toBe('Imported 1 templates; 1 rows rejected.');
    expect(page.warning()).toContain('Synthetic medical');
    expect(element.textContent).toContain('Line 3: Department missing');

    await page.importCsv(event(new File(['bad'], 'bad.csv')));
    http
      .expectOne('/api/admin/access-templates/import')
      .flush(
        { title: 'Invalid template file', detail: 'Line 1: header' },
        { status: 400, statusText: 'Bad Request' },
      );
    expect(page.message()).toBe('Line 1: header');
    http.verify();
  });

  it('reports unavailable lookups', () => {
    TestBed.configureTestingModule({
      imports: [AccessTemplates],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    const page = TestBed.createComponent(AccessTemplates).componentInstance;
    const http = TestBed.inject(HttpTestingController);
    http
      .expectOne('/api/admin/departments?includeInactive=true')
      .flush(null, { status: 403, statusText: 'Forbidden' });
    http.match(() => true);
    expect(page.message()).toContain('unavailable');
    expect(page.busy()).toBe(false);
  });

  it('binds form controls, group rows and row actions in the rendered page', () => {
    const { fixture, page, element, http } = setup();
    const query = <T extends Element>(selector: string) => element.querySelector<T>(selector)!;
    const type = (selector: string, value: string, event = 'input') => {
      const control = query<HTMLInputElement | HTMLSelectElement>(selector);
      control.value = value;
      control.dispatchEvent(new Event(event));
      fixture.detectChanges();
    };
    const button = (text: string) =>
      Array.from(element.querySelectorAll('button')).find(
        (item) => item.textContent?.trim() === text,
      )!;

    type('#template-name', 'Rendered');
    type('#template-description', 'Rendered description');
    type('#template-departmentId', '1', 'change');
    type('#template-sku', 'synthetic-e3');
    const ehr = query<HTMLInputElement>('#template-ehr');
    ehr.checked = true;
    ehr.dispatchEvent(new Event('change'));
    button('Add group').click();
    button('Add group').click();
    fixture.detectChanges();
    type('#group-type-0', 'AD_Distribution', 'change');
    type('#group-name-0', 'Rendered group');
    type('#group-identifier-0', 'rendered');
    const required = query<HTMLInputElement>('#group-required-0');
    required.checked = true;
    required.dispatchEvent(new Event('change'));
    button('Remove group 2').click();
    fixture.detectChanges();
    type('#template-search', 'synthetic');
    expect(page.form()).toMatchObject({
      name: 'Rendered',
      description: 'Rendered description',
      departmentId: '1',
      m365LicenseSku: 'synthetic-e3',
      ehrAccessRequired: true,
      groups: [
        {
          groupType: 'AD_Distribution',
          groupName: 'Rendered group',
          groupIdentifier: 'rendered',
          isRequired: true,
        },
      ],
    });
    expect(page.search()).toBe('synthetic');

    query<HTMLFormElement>('form').dispatchEvent(new Event('submit'));
    http
      .expectOne('/api/admin/access-templates')
      .flush({ template: medical, overlaps: [] }, { status: 201, statusText: 'Created' });
    http.expectOne(listUrl).flush([medical]);
    fixture.detectChanges();

    button('Edit').click();
    fixture.detectChanges();
    expect(page.editing()?.id).toBe(1);
    button('Cancel').click();
    expect(page.editing()).toBe(null);
    fixture.detectChanges();
    button('Clone').click();
    http
      .expectOne('/api/admin/access-templates/1/clone')
      .flush(null, { status: 404, statusText: 'Missing' });
    fixture.detectChanges();
    button('Deactivate').click();
    http
      .expectOne('/api/admin/access-templates/1/deactivate')
      .flush(null, { status: 404, statusText: 'Missing' });
    fixture.detectChanges();
    vi.spyOn(page, 'exportCsv').mockImplementation(() => undefined);
    button('Export CSV').click();
    expect(page.exportCsv).toHaveBeenCalledOnce();
    vi.spyOn(page, 'importCsv').mockResolvedValue();
    query<HTMLInputElement>('#template-import').dispatchEvent(new Event('change'));
    expect(page.importCsv).toHaveBeenCalledOnce();
    http.verify();
  });

  it('previews matched templates and combined access as the profile changes', () => {
    const { fixture, page, element, http } = setup();
    const choose = (key: string, value: string) => {
      const select = element.querySelector<HTMLSelectElement>('#preview-' + key)!;
      select.value = value;
      select.dispatchEvent(new Event('change'));
      fixture.detectChanges();
    };
    const previewUrl = '/api/admin/access-templates/preview';
    // Inactive lookups are not offered for a hypothetical employee.
    expect(
      Array.from(element.querySelectorAll('#preview-departmentId option')).map((x) =>
        x.textContent?.trim(),
      ),
    ).toEqual(['No department', 'Synthetic medical']);

    choose('departmentId', '1');
    expect(page.previewMessage()).toBe('Updating preview…');
    const first = http.expectOne(previewUrl);
    expect(first.request.method).toBe('POST');
    expect(first.request.body).toEqual({
      departmentId: 1,
      locationId: null,
      jobTitleId: null,
      specialtyId: null,
    });
    first.flush({
      templates: [
        {
          id: 1,
          name: 'Synthetic medical',
          m365LicenseSku: 'ENTERPRISEPACK',
          ehrAccessRequired: true,
          matchedOn: 'Department: Synthetic medical',
        },
      ],
      groups: [
        {
          groupType: 'AD_Security',
          groupName: 'Required group',
          groupIdentifier: 'required',
          isRequired: true,
          templateIds: [1],
        },
      ],
      m365LicenseSku: 'ENTERPRISEPACK',
      candidateLicenseSkus: ['ENTERPRISEPACK'],
      licenseRequiresReview: false,
      ehrAccessRequired: true,
    });
    fixture.detectChanges();
    const matched = element.querySelector('[aria-label="Matched templates"]')!.textContent!;
    expect(matched).toContain('Synthetic medical');
    expect(matched).toContain('Department: Synthetic medical');
    expect(matched).toContain('EHR access');
    expect(element.textContent).toContain('Microsoft 365 license: ENTERPRISEPACK');
    expect(element.textContent).toContain('EHR access: Required');
    expect(element.querySelector('[aria-label="Combined groups"]')!.textContent).toContain(
      'AD_Security: Required group (required) · required',
    );
    expect(page.previewMessage()).toBe('');

    // A newer profile cancels the pending preview so a slow response cannot overwrite it.
    choose('locationId', '1');
    const stale = http.expectOne(previewUrl);
    choose('jobTitleId', '1');
    expect(stale.cancelled).toBe(true);
    const latest = http.expectOne(previewUrl);
    expect(latest.request.body).toMatchObject({ departmentId: 1, locationId: 1, jobTitleId: 1 });
    latest.flush({
      templates: [
        {
          id: 1,
          name: 'Synthetic medical',
          m365LicenseSku: 'ENTERPRISEPACK',
          ehrAccessRequired: false,
          matchedOn: 'Department: Synthetic medical',
        },
        {
          id: 2,
          name: 'Frontline',
          m365LicenseSku: 'DESKLESSPACK',
          ehrAccessRequired: false,
          matchedOn: 'JobTitle: Synthetic nurse',
        },
      ],
      groups: [],
      m365LicenseSku: null,
      candidateLicenseSkus: ['DESKLESSPACK', 'ENTERPRISEPACK'],
      licenseRequiresReview: true,
      ehrAccessRequired: false,
    });
    fixture.detectChanges();
    expect(element.textContent).toContain(
      'Microsoft 365 license: IT review required (DESKLESSPACK, ENTERPRISEPACK)',
    );
    expect(element.textContent).toContain('EHR access: Not required');
    expect(element.textContent).toContain('No groups.');

    choose('specialtyId', '1');
    http.expectOne(previewUrl).flush({
      templates: [],
      groups: [],
      m365LicenseSku: null,
      candidateLicenseSkus: [],
      licenseRequiresReview: false,
      ehrAccessRequired: false,
    });
    fixture.detectChanges();
    expect(element.textContent).toContain('No active templates match this profile.');

    choose('departmentId', '');
    http
      .expectOne(previewUrl)
      .flush(
        { detail: 'Choose an active location, department, job title and specialty.' },
        { status: 400, statusText: 'Bad Request' },
      );
    fixture.detectChanges();
    expect(page.preview()).toBe(null);
    expect(page.previewMessage()).toBe(
      'Choose an active location, department, job title and specialty.',
    );
    choose('departmentId', '1');
    http.expectOne(previewUrl).flush(null, { status: 403, statusText: 'Forbidden' });
    expect(page.previewMessage()).toBe(
      'Preview unavailable. Check your permissions and connection.',
    );
    http.verify();
  });
});
