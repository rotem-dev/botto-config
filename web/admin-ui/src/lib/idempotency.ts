/** One Idempotency-Key per attempt: the same identical body keeps its key until the service has answered it. */
export function createIdempotencyKeys(newKey: () => string = () => crypto.randomUUID()) {
  const unanswered = new Map<string, string>();
  return {
    keyFor(body: string): string {
      const key = unanswered.get(body) ?? newKey();
      unanswered.set(body, key);
      return key;
    },
    answered(body: string): void {
      unanswered.delete(body);
    },
    clear(): void {
      unanswered.clear();
    },
  };
}

export type IdempotencyKeys = ReturnType<typeof createIdempotencyKeys>;
