export function agentVersion(moduleUrl: string, packageName: string): string;
export function readSkill(file: string | URL): string;
export function readJson(path: string, fallback: () => unknown): Promise<unknown>;
export function replaceJson(path: string, value: unknown, options: {
  createDirectory: boolean;
  indent?: number;
  suffix: string;
}): Promise<void>;
export function cachedToken(token: { value: string; expiresAt: number } | undefined, now: number): string | undefined;
export const MaxRateLimitWaits: number;
export const RateLimitedRequestTimeoutMs: number;
export function retryAfterMs(response: Response): number;
export function sendWaitingOutRateLimit(
  send: () => Promise<Response>,
  body: RequestInit["body"],
  wait?: (milliseconds: number) => Promise<void>,
): Promise<Response>;
