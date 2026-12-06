import { useMe } from '../api/queries';
import { useServices } from './services';

/** The name the service reports; the configured one only until /me has answered. */
export function useEnvironmentName(): string {
  const { config } = useServices();
  return useMe().data?.environment ?? config.environmentName;
}
