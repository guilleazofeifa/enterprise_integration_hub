import { Component, inject, signal } from '@angular/core';
import { JsonPipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { MatButtonModule } from '@angular/material/button';
import { MatCardModule } from '@angular/material/card';
import { MsalService } from '@azure/msal-angular';
import { authConfig } from './auth-config';

@Component({
  selector: 'app-home',
  imports: [JsonPipe, MatButtonModule, MatCardModule],
  template: `
    <mat-card>
      <mat-card-header><mat-card-title>Signed in as {{ account?.username }}</mat-card-title></mat-card-header>
      <mat-card-content>
        <p>Calls <code>{{ api }}/whoami</code> with the Entra access token.</p>
        <pre>{{ result() | json }}</pre>
      </mat-card-content>
      <mat-card-actions>
        <button mat-flat-button (click)="callApi()">Call /whoami</button>
        <button mat-button (click)="logout()">Sign out</button>
      </mat-card-actions>
    </mat-card>
  `,
  styles: ['mat-card { max-width: 640px; margin: 2rem auto; }'],
})
export class Home {
  private readonly http = inject(HttpClient);
  private readonly msal = inject(MsalService);
  protected readonly api = authConfig.apiBase;
  protected readonly result = signal<unknown>(null);
  protected readonly account = this.msal.instance.getAllAccounts()[0];

  callApi() {
    this.http.get(`${this.api}/whoami`).subscribe({
      next: (r) => this.result.set(r),
      error: (e) => this.result.set({ status: e.status, message: e.message }),
    });
  }

  logout() {
    this.msal.logoutRedirect();
  }
}
