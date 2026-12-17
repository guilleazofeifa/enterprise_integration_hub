import { TestBed } from '@angular/core/testing';
import { MsalService } from '@azure/msal-angular';
import { of } from 'rxjs';
import { App } from './app';

describe('App', () => {
  it('creates and handles the MSAL redirect', async () => {
    const handle = vi.fn(() => of(null));
    await TestBed.configureTestingModule({
      imports: [App],
      providers: [{ provide: MsalService, useValue: { handleRedirectObservable: handle } }],
    }).compileComponents();
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    expect(handle).toHaveBeenCalled();
  });
});
