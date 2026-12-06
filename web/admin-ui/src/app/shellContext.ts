import { useOutletContext } from 'react-router';
import type { Me } from '../api/types';

export const useShellMe = () => useOutletContext<{ me: Me }>().me;
