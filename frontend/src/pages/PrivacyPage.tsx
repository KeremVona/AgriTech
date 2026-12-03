import { usePageTitle } from '../hooks/usePageTitle.ts';
import { PRIVACY } from '../content/legal.ts';
import { LegalPage } from '../components/Legal/LegalPage.tsx';

export function PrivacyPage() {
  usePageTitle('Privacy');
  return <LegalPage doc={PRIVACY} />;
}
