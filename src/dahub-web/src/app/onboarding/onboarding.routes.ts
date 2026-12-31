import { Routes } from '@angular/router';
import { workflows } from '../permissions';
import { OnboardingWizard } from './onboarding-wizard';

export const onboardingRoutes: Routes = [
  {
    path: '',
    title: 'Onboarding | DaHub',
    component: OnboardingWizard,
    data: workflows.onboarding,
  },
];
