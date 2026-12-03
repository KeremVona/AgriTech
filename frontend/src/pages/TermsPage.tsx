import { usePageTitle } from '../hooks/usePageTitle.ts';
import { TERMS } from '../content/legal.ts';
import { LegalPage } from '../components/Legal/LegalPage.tsx';

export function TermsPage() {
  usePageTitle('Terms of use');
  return <LegalPage doc={TERMS} />;
}
