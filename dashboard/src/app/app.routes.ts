import { Routes } from '@angular/router';
import { authGuard } from './core/auth.guard';
import { EnqueuePage } from './pages/enqueue';
import { HealthPage } from './pages/health';
import { ShiftDetailPage } from './pages/shift-detail';
import { ShiftListPage } from './pages/shift-list';
import { SignInPage } from './pages/sign-in';
import { WorkbenchesPage } from './pages/workbenches';

export const routes: Routes = [
  { path: 'sign-in', component: SignInPage, title: 'Sign in - Nightshift' },
  {
    path: '',
    canActivate: [authGuard],
    children: [
      { path: '', pathMatch: 'full', redirectTo: 'shifts' },
      { path: 'shifts', component: ShiftListPage, title: 'Shifts - Nightshift' },
      { path: 'shifts/:id', component: ShiftDetailPage, title: 'Shift - Nightshift' },
      { path: 'new', component: EnqueuePage, title: 'Queue an issue - Nightshift' },
      { path: 'workbenches', component: WorkbenchesPage, title: 'Workbenches - Nightshift' },
      { path: 'health', component: HealthPage, title: 'Health - Nightshift' },
    ],
  },
  { path: '**', redirectTo: 'shifts' },
];
