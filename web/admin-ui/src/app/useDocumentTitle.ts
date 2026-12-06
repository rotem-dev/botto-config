import { useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { useEnvironmentName } from './useEnvironmentName';

export function useDocumentTitle(page: string) {
  const { t } = useTranslation();
  const environment = useEnvironmentName();
  useEffect(() => {
    document.title = t('app.title', { page, environment });
  }, [page, environment, t]);
}
