import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { describe, expect, it } from 'vitest';
import { ReferenceData, catalogs } from './reference-data';

function setup() {
  TestBed.configureTestingModule({
    imports: [ReferenceData],
    providers: [provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(ReferenceData);
  return { fixture, page: fixture.componentInstance, http: TestBed.inject(HttpTestingController) };
}

const site = {
  id: 1,
  siteCode: 'SYN-1',
  name: 'Synthetic clinic',
  address: null,
  phone: null,
  isActive: true,
};
const listUrl = (path: string) => `/api/admin/${path}?includeInactive=true`;

describe('Reference data administration', () => {
  it('lists, searches and adds a location that appears immediately', () => {
    const { fixture, page, http } = setup();
    http
      .expectOne(listUrl('locations'))
      .flush([site, { ...site, id: 2, siteCode: 'SYN-2', name: 'Other', isActive: false }]);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    expect(element.querySelectorAll('tbody tr')).toHaveLength(2);
    expect(element.textContent).toContain('Inactive');
    page.search.set('clinic');
    fixture.detectChanges();
    expect(element.querySelectorAll('tbody tr')).toHaveLength(1);
    page.search.set('nothing');
    fixture.detectChanges();
    expect(element.textContent).toContain('No entries found.');

    page.save();
    expect(page.message()).toBe('Site code is required.');
    page.set('siteCode', ' SYN-3 ');
    page.set('name', 'New site');
    page.set('address', '   ');
    page.save();
    const create = http.expectOne('/api/admin/locations');
    expect(create.request.method).toBe('POST');
    expect(create.request.body).toEqual({
      siteCode: 'SYN-3',
      name: 'New site',
      address: null,
      phone: null,
    });
    create.flush({ ...site, id: 3, siteCode: 'SYN-3', name: 'New site' });
    http.expectOne(listUrl('locations')).flush([site, { ...site, id: 3, siteCode: 'SYN-3' }]);
    expect(page.message()).toBe('Saved.');
    expect(page.rows()).toHaveLength(2);
    expect(page.busy()).toBe(false);
    http.verify();
  });

  it('edits a job title EHR default and toggles active state', () => {
    const { page, http } = setup();
    http.expectOne(listUrl('locations')).flush([]);
    page.select(catalogs[2]);
    const title = { id: 4, title: 'Synthetic title', ehrAccessDefault: true, isActive: true };
    http.expectOne(listUrl('job-titles')).flush([title]);
    page.edit(title);
    expect(page.values()).toEqual({ title: 'Synthetic title', ehrAccessDefault: true });
    page.set('ehrAccessDefault', false);
    page.save();
    const update = http.expectOne('/api/admin/job-titles/4');
    expect(update.request.method).toBe('PUT');
    expect(update.request.body).toEqual({ title: 'Synthetic title', ehrAccessDefault: false });
    update.flush({ ...title, ehrAccessDefault: false });
    http.expectOne(listUrl('job-titles')).flush([{ ...title, ehrAccessDefault: false }]);
    expect(page.editing()).toBe(null);

    page.toggle(title);
    const deactivate = http.expectOne('/api/admin/job-titles/4/deactivate');
    expect(deactivate.request.method).toBe('PATCH');
    deactivate.flush(null);
    http.expectOne(listUrl('job-titles')).flush([{ ...title, isActive: false }]);
    expect(page.message()).toBe('Deactivated.');
    page.toggle({ ...title, isActive: false });
    http.expectOne('/api/admin/job-titles/4/activate').flush(null);
    http.expectOne(listUrl('job-titles')).flush([title]);
    expect(page.message()).toBe('Activated.');
    http.verify();
  });

  it('renders department OU path and checkbox fields and cancels editing', () => {
    const { fixture, page, http } = setup();
    http.expectOne(listUrl('locations')).flush([]);
    page.select(catalogs[1]);
    const department = {
      id: 5,
      name: 'Synthetic',
      ouPath: 'OU=Example,DC=example,DC=test',
      isActive: true,
    };
    http.expectOne(listUrl('departments')).flush([department]);
    page.edit(department);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    expect((element.querySelector('#field-ouPath') as HTMLInputElement).value).toBe(
      department.ouPath,
    );
    expect(element.textContent).toContain('Edit departments');
    (element.querySelector('#field-name') as HTMLInputElement).value = 'Renamed';
    element.querySelector('#field-name')!.dispatchEvent(new Event('input'));
    expect(page.values()['name']).toBe('Renamed');
    page.reset();
    expect(page.editing()).toBe(null);

    page.select(catalogs[2]);
    http
      .expectOne(listUrl('job-titles'))
      .flush([{ id: 1, title: 'T', ehrAccessDefault: true, isActive: true }]);
    fixture.detectChanges();
    expect(element.textContent).toContain('Yes');
    const checkbox = element.querySelector('#field-ehrAccessDefault') as HTMLInputElement;
    checkbox.checked = true;
    checkbox.dispatchEvent(new Event('change'));
    expect(page.values()['ehrAccessDefault']).toBe(true);
    const search = element.querySelector('#catalog-search') as HTMLInputElement;
    search.value = 't';
    search.dispatchEvent(new Event('input'));
    expect(page.search()).toBe('t');
    http.verify();
  });

  it.each([
    [400, null, 'Check the required fields'],
    [409, 'urn:dahub:lookup:duplicate-key', 'already exists'],
    [409, 'urn:dahub:lookup:concurrent-change', 'catalog changed'],
    [404, null, 'no longer exists'],
    [403, null, 'Reference data unavailable'],
    [500, null, 'Reference data unavailable'],
  ])('explains a %s response (%s)', (status, type, text) => {
    const { page, http } = setup();
    http.expectOne(listUrl('locations')).flush([]);
    page.select(catalogs[3]);
    http.expectOne(listUrl('specialties')).flush([]);
    page.set('name', 'Specialty');
    page.save();
    http.expectOne('/api/admin/specialties').flush({ type }, { status, statusText: 'Error' });
    expect(page.message()).toContain(text);
    expect(page.busy()).toBe(false);
    http.verify();
  });

  it('ignores a list response for a catalog that is no longer selected', () => {
    const { page, http } = setup();
    const stale = http.expectOne(listUrl('locations'));
    page.catalog.set(catalogs[3]);
    stale.flush([site]);
    expect(page.rows()).toEqual([]);
  });

  it('reports a list failure', () => {
    const { page, http } = setup();
    http.expectOne(listUrl('locations')).flush(null, { status: 500, statusText: 'Error' });
    expect(page.message()).toContain('unavailable');
  });

  it('removes old row actions when the selected catalog fails to load', () => {
    const { fixture, page, http } = setup();
    http.expectOne(listUrl('locations')).flush([site]);
    const element = fixture.nativeElement as HTMLElement;
    fixture.detectChanges();
    expect(element.querySelectorAll('tbody button')).toHaveLength(2);

    page.select(catalogs[1]);
    http.expectOne(listUrl('departments')).flush(null, { status: 500, statusText: 'Error' });
    fixture.detectChanges();

    expect(element.querySelectorAll('tbody button')).toHaveLength(0);
    expect(element.textContent).not.toContain(site.name);
    expect(page.message()).toContain('unavailable');
    http.verify();
  });

  it('keeps the current catalog loading when a previous request fails', () => {
    const { page, http } = setup();
    const stale = http.expectOne(listUrl('locations'));
    page.select(catalogs[1]);
    const current = http.expectOne(listUrl('departments'));

    stale.flush(null, { status: 500, statusText: 'Error' });
    expect(page.busy()).toBe(true);
    expect(page.message()).toBe('');

    current.flush([]);
    expect(page.busy()).toBe(false);
    http.verify();
  });
});
