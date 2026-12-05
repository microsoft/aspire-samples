/**
 * The task board: an in-memory view of recent tasks. The API adds a task when it publishes it, and
 * updates it from the `task_status` and `results` messages the workers send back. The UI follows
 * it over server-sent events (`GET /tasks/stream`).
 *
 * The board is capped at MAX_TASKS (oldest first out) and is per API instance; a real system would
 * keep task state in a database. Tasks waiting for a result are tracked apart from the board, so
 * clearing or trimming it doesn't change the pending and turnaround metrics. Lists and stream
 * snapshots carry task summaries; the document and the result details come with `get`.
 */
import { tasksPending, taskTurnaround } from './telemetry.js';

const MAX_TASKS = 500;
const SNAPSHOT_SIZE = 50;
export const MAX_SUBSCRIBERS = 50;

export const STATUSES = /** @type {const} */ (['queued', 'processing', 'completed', 'failed']);

/**
 * @typedef {{ headline: string, facts: { label: string, value: string }[], details: Record<string, unknown> }} TaskResult
 * @typedef {{
 *   id: string, type: string, name: string, data: string, status: typeof STATUSES[number],
 *   worker: string, createdAt: string, startedAt?: string, completedAt?: string, durationMs?: number,
 *   result?: TaskResult, error?: { type: string, message: string }, traceId?: string
 * }} Task
 */

/** @type {Map<string, Task>} */
const tasks = new Map();
/** Published tasks without a result yet, by id. @type {Map<string, { type: string, createdAt: string }>} */
const outstanding = new Map();
/** @type {Set<(json: string) => void>} */
const subscribers = new Set();
let notifyPending = false;

/** Coalesces bursts of updates into one push per tick, serialized once for every subscriber. */
function changed() {
  if (notifyPending || subscribers.size === 0) return;
  notifyPending = true;
  setTimeout(() => {
    notifyPending = false;
    const json = JSON.stringify(snapshot());
    for (const send of subscribers) send(json);
  }, 100);
}

/** Stops counting a task as pending: it reported a result, or never reached the broker. @param {string} taskId */
function retire(taskId) {
  const submitted = outstanding.get(taskId);
  if (submitted) {
    outstanding.delete(taskId);
    tasksPending.add(-1, { 'taskqueue.task.type': submitted.type });
  }
  return submitted;
}

/** @param {Task} task */
export function add(task) {
  tasks.set(task.id, task);
  outstanding.set(task.id, { type: task.type, createdAt: task.createdAt });
  tasksPending.add(1, { 'taskqueue.task.type': task.type });
  for (const oldest of tasks.keys()) {
    if (tasks.size <= MAX_TASKS) break;
    tasks.delete(oldest);
  }
  changed();
}

/** Removes a task whose message never reached the broker. @param {string} taskId */
export function remove(taskId) {
  retire(taskId);
  tasks.delete(taskId);
  changed();
}

/** @param {string} taskId */
export const get = (taskId) => tasks.get(taskId);

/**
 * A task without its document and result details, as lists and snapshots show it.
 * @param {Task} task
 */
export function summary({ data: _data, result, ...task }) {
  return result ? { ...task, result: { headline: result.headline, facts: result.facts } } : task;
}

/** Newest first, as summaries. @param {number} limit */
export const list = (limit) => [...tasks.values()].reverse().slice(0, limit).map(summary);

/** Empties the board. Tasks still in RabbitMQ stay pending until their results arrive. */
export function clear() {
  const count = tasks.size;
  tasks.clear();
  changed();
  return count;
}

/** @param {{ taskId: string, worker: string, startedAt: string }} update */
export function markProcessing({ taskId, worker, startedAt }) {
  const task = tasks.get(taskId);
  if (!task || task.status !== 'queued') return task;
  Object.assign(task, { status: 'processing', worker, startedAt });
  changed();
  return task;
}

/**
 * Records a worker's outcome, plus the task's turnaround (submitted -> result) metric, also for a
 * task cleared from the board while it was in flight. The first result wins: a duplicate (a
 * redelivery) changes neither the metrics nor the outcome and duration on the board.
 * @param {{ taskId: string, status: 'completed' | 'failed', worker: string, completedAt: string, durationMs: number, result?: TaskResult, error?: Task['error'] }} update
 * @returns {{ task?: Task, duplicate: boolean }} the task, unless it has left the board
 */
export function markFinished({ taskId, status, worker, completedAt, durationMs, result, error }) {
  const task = tasks.get(taskId);
  if (task && (task.status === 'completed' || task.status === 'failed')) return { task, duplicate: true };

  const submitted = retire(taskId);
  if (submitted) {
    const turnaround = (Date.parse(completedAt) - Date.parse(submitted.createdAt)) / 1000;
    if (turnaround >= 0) taskTurnaround.record(turnaround, { 'taskqueue.task.type': submitted.type, 'taskqueue.task.outcome': status });
  }
  if (!task) return { duplicate: false }; // cleared from the board while it was in flight
  // Only the field that applies: `result` and `error` are optional, never null.
  Object.assign(task, { status, worker, completedAt, durationMs }, result && { result }, error && { error });
  changed();
  return { task, duplicate: false };
}

/** The latest tasks plus totals by status and per task type (one type per worker), as pushed to the UI. */
export function snapshot() {
  const totals = Object.fromEntries(STATUSES.map((status) => [status, 0]));
  /** @type {Record<string, Record<string, number> & { durationMs: number }>} */
  const byType = {};
  for (const task of tasks.values()) {
    totals[task.status] += 1;
    const stats = (byType[task.type] ??= { ...Object.fromEntries(STATUSES.map((status) => [status, 0])), durationMs: 0 });
    stats[task.status] += 1;
    if (task.status === 'completed') stats.durationMs += task.durationMs ?? 0;
  }
  const workers = Object.fromEntries(
    Object.entries(byType).map(([type, { durationMs, ...counts }]) => [
      type,
      { ...counts, averageDurationMs: counts.completed ? Math.round(durationMs / counts.completed) : null },
    ]),
  );
  return { tasks: list(SNAPSHOT_SIZE), totals: { ...totals, all: tasks.size }, workers };
}

/**
 * Follows the board: `send` gets each new snapshot as JSON. Returns undefined, without
 * subscribing, when MAX_SUBSCRIBERS are already following it.
 * @param {(json: string) => void} send
 * @returns {(() => void) | undefined} unsubscribe
 */
export function subscribe(send) {
  if (subscribers.size >= MAX_SUBSCRIBERS) return undefined;
  subscribers.add(send);
  return () => subscribers.delete(send);
}
