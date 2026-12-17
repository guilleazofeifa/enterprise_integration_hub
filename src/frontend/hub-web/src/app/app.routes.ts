import { Routes } from '@angular/router';
import { MsalGuard } from '@azure/msal-angular';
import { Home } from './home';

export const routes: Routes = [{ path: '', component: Home, canActivate: [MsalGuard] }];
