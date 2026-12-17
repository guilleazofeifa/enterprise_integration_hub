import { Component, OnInit, inject } from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { MsalService } from '@azure/msal-angular';

@Component({
  imports: [RouterOutlet],
  selector: 'app-root',
  template: '<router-outlet />',
})
export class App implements OnInit {
  private readonly msal = inject(MsalService);

  ngOnInit() {
    this.msal.handleRedirectObservable().subscribe();
  }
}
