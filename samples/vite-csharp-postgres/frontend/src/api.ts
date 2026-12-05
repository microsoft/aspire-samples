import { context, SpanStatusCode, trace, type Attributes } from '@opentelemetry/api';

export type Category = 'Hardware' | 'Software' | 'Access' | 'Network';
export type Priority = 'Low' | 'Medium' | 'High' | 'Critical';
export type Status = 'New' | 'InProgress' | 'Resolved';

export interface ServiceRequest {
  id: number;
  title: string;
  category: Category;
  priority: Priority;
  status: Status;
  requestedBy: string;
  assignedTo: string | null;
  createdAt: string;
  dueAt: string;
  resolvedAt: string | null;
  isOverdue: boolean;
  /** Changes on every save; sent back with a change so it only applies to the request as this page showed it. */
  version: number;
}

export interface QueueSummary {
  open: number;
  unassigned: number;
  inProgress: number;
  critical: number;
  overdue: number;
  resolvedLast24Hours: number;
}

export interface NewRequest {
  title: string;
  requestedBy: string;
  category: Category;
  priority: Priority;
}

export interface RequestChanges {
  title?: string;
  priority?: Priority;
  status?: Status;
  assignedTo?: string;
  /** The version the change was decided on. The API answers 409 if someone else has changed the request since. */
  version?: number;
}

interface ProblemDetails {
  title?: string;
  detail?: string;
  errors?: Record<string, string[]>;
}

/** A failed API call, with the problem details' message and the HTTP status code. */
export class ApiError extends Error {
  status: number;

  constructor(message: string, status: number) {
    super(message);
    this.status = status;
  }
}

async function call<T>(method: string, path: string, body?: unknown): Promise<T> {
  const response = await fetch(`/api${path}`, {
    method,
    headers: body ? { 'Content-Type': 'application/json' } : undefined,
    body: body ? JSON.stringify(body) : undefined,
  });
  if (response.status === 204) return undefined as T;

  const data = await response.json().catch(() => null);
  if (!response.ok) {
    // The API answers errors with RFC 9457 problem details; validation problems list errors per field.
    const problem = (data ?? {}) as ProblemDetails;
    const fieldError = problem.errors ? Object.values(problem.errors).flat()[0] : undefined;
    throw new ApiError(fieldError ?? problem.detail ?? problem.title ?? `${method} ${path} failed (${response.status})`, response.status);
  }
  return data as T;
}

/** The API's maximum page size. */
const PAGE_SIZE = 100;

export const api = {
  /** The whole queue, page by page. `inSpan` keeps every page's fetch in the caller's span. */
  async list(inSpan: InSpan): Promise<ServiceRequest[]> {
    const byId = new Map<number, ServiceRequest>();
    for (let offset = 0; ; offset += PAGE_SIZE) {
      const page = await inSpan(() => call<ServiceRequest[]>('GET', `/requests?offset=${offset}&limit=${PAGE_SIZE}`));
      // If the queue changes between pages a request can show up twice; keep one copy.
      page.forEach((request) => byId.set(request.id, request));
      if (page.length < PAGE_SIZE) return [...byId.values()];
    }
  },
  summary: () => call<QueueSummary>('GET', '/queue/summary'),
  raise: (request: NewRequest) => call<ServiceRequest>('POST', '/requests', request),
  update: (id: number, changes: RequestChanges) => call<ServiceRequest>('PATCH', `/requests/${id}`, changes),
  remove: (id: number, version: number) => call<void>('DELETE', `/requests/${id}?version=${version}`),
};

// No-op until telemetry.ts registers a provider (run mode only).
const tracer = trace.getTracer('servicedesk-frontend');

export type InSpan = <R>(fn: () => R) => R;

/**
 * Runs a UI action in its own span. Wrap each fetch in `inSpan` so it is parented to the action span even
 * after an `await` (the web SDK's default context manager doesn't follow async continuations).
 */
export function traced<T>(name: string, attributes: Attributes, action: (inSpan: InSpan) => Promise<T>): Promise<T> {
  return tracer.startActiveSpan(name, { attributes }, async (span) => {
    const active = context.active();
    try {
      return await action((fn) => context.with(active, fn));
    } catch (err) {
      span.setStatus({ code: SpanStatusCode.ERROR, message: err instanceof Error ? err.message : String(err) });
      throw err;
    } finally {
      span.end();
    }
  });
}
