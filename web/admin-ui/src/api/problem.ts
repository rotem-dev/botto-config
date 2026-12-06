import { isAxiosError } from 'axios';
import type { Problem, ProblemItem } from './types';

/** An API failure, reduced to what the UI may show or branch on. It never carries request bodies or tokens. */
export class ApiError extends Error {
  readonly status: number;
  readonly items: ProblemItem[];
  readonly retryAfterSeconds?: number;

  constructor(status: number, items: ProblemItem[], retryAfterSeconds?: number) {
    super(status === 0 ? 'The request did not reach the service.' : `The service answered ${status}.`);
    this.name = 'ApiError';
    this.status = status;
    this.items = items;
    this.retryAfterSeconds = retryAfterSeconds;
  }

  get isNetwork(): boolean {
    return this.status === 0;
  }

  hasCode(code: string): boolean {
    return this.items.some((item) => item.code === code);
  }
}

export function toApiError(error: unknown): ApiError {
  if (error instanceof ApiError) return error;
  if (!isAxiosError(error) || !error.response) return new ApiError(0, []);
  const { status, data, headers } = error.response;
  const problem = (typeof data === 'object' && data !== null ? data : {}) as Partial<Problem>;
  const retryAfter = Number(headers['retry-after']);
  return new ApiError(status, Array.isArray(problem.errors) ? problem.errors : [], retryAfter > 0 ? retryAfter : undefined);
}

/** The operation a change-set error belongs to: `index`, or the number in /operations/{i}/... */
export function operationIndex(item: ProblemItem): number | undefined {
  if (typeof item.index === 'number') return item.index;
  const match = /^\/operations\/(\d+)(\/|$)/.exec(item.pointer);
  return match ? Number(match[1]) : undefined;
}
