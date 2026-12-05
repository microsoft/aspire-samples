import { DatePipe } from '@angular/common';
import {
  ChangeDetectionStrategy,
  Component,
  OnInit,
  computed,
  inject,
  signal,
} from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatIconModule, MatIconRegistry } from '@angular/material/icon';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { MatTooltipModule } from '@angular/material/tooltip';

import { BookVisitPanel } from './book-visit/book-visit';
import { ClinicApi, toProblem } from './clinic-api';
import { Owner, Problem, Stats, Vet, Visit, VisitReason, isoDate, parseLocal } from './models';
import { OwnersPanel } from './owners/owners';
import { SchedulePanel } from './schedule/schedule';

const SCHEDULE_DAYS = 5;

/** Replaces the item with the same ID, or adds it, so a response a reload already included isn't listed twice. */
function upsert<T extends { id: number }>(items: T[], item: T): T[] {
  return [...items.filter((existing) => existing.id !== item.id), item];
}

@Component({
  selector: 'app-root',
  imports: [
    DatePipe,
    MatButtonModule,
    MatIconModule,
    MatProgressBarModule,
    MatTooltipModule,
    BookVisitPanel,
    OwnersPanel,
    SchedulePanel,
  ],
  templateUrl: './app.html',
  styleUrl: './app.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class App implements OnInit {
  private readonly api = inject(ClinicApi);

  protected readonly scheduleDays = SCHEDULE_DAYS;
  protected readonly today = new Date();
  protected readonly loading = signal(true);
  protected readonly problem = signal<Problem | null>(null);
  protected readonly stats = signal<Stats | null>(null);
  protected readonly owners = signal<Owner[]>([]);
  protected readonly vets = signal<Vet[]>([]);
  protected readonly reasons = signal<VisitReason[]>([]);
  protected readonly visits = signal<Visit[]>([]);
  protected readonly lastBookedId = signal<number | null>(null);
  protected readonly selectedDay = signal(isoDate(new Date()));

  /** Bookings, check-outs, cancellations, and registrations applied so far, so a reload can tell it's stale. */
  private changesApplied = 0;

  protected readonly summary = computed(() => {
    const stats = this.stats();
    return stats
      ? [
          { label: 'owners', value: stats.owners },
          { label: 'pets', value: stats.pets },
          { label: 'vets', value: stats.vets },
          { label: 'visits today', value: stats.visitsToday },
          { label: 'upcoming', value: stats.upcomingVisits },
        ]
      : [];
  });

  constructor() {
    // Render every <mat-icon> with the Material Symbols (outlined) font.
    inject(MatIconRegistry).setDefaultFontSetClass('material-symbols-outlined');
  }

  ngOnInit(): void {
    this.load();
  }

  protected load(): void {
    const changesBefore = this.changesApplied;
    this.loading.set(true);
    this.problem.set(null);
    this.api.loadFrontDesk(SCHEDULE_DAYS).subscribe({
      next: (desk) => {
        // A change applied while this loaded may be missing from the response, so load again instead.
        if (this.changesApplied !== changesBefore) {
          this.load();
          return;
        }
        this.stats.set(desk.stats);
        this.owners.set(desk.owners);
        this.vets.set(desk.vets);
        this.reasons.set(desk.reasons);
        this.visits.set(desk.visits);
        this.loading.set(false);
      },
      error: (error: unknown) => {
        this.problem.set(toProblem(error));
        this.loading.set(false);
      },
    });
  }

  protected onBooked(visit: Visit): void {
    this.changesApplied++;
    // A reload that finished before this response may already list and count the visit.
    if (!this.visits().some((existing) => existing.id === visit.id)) {
      this.adjustStats(visit, 1);
    }
    // The schedule shows only the loaded days; the form confirms visits booked further ahead.
    const day = visit.startsAt.slice(0, 10);
    const lastDay = new Date();
    lastDay.setDate(lastDay.getDate() + SCHEDULE_DAYS - 1);
    if (day > isoDate(lastDay)) {
      return;
    }
    this.lastBookedId.set(visit.id);
    this.selectedDay.set(day);
    this.visits.update((visits) =>
      upsert(visits, visit).sort((a, b) => a.startsAt.localeCompare(b.startsAt) || a.id - b.id),
    );
  }

  protected onVisitChanged(visit: Visit): void {
    this.changesApplied++;
    const previous = this.visits().find((existing) => existing.id === visit.id);
    this.visits.update((visits) =>
      visits.map((existing) => (existing.id === visit.id ? visit : existing)),
    );
    // A reload that finished before this response may already show, and count, the new status.
    if (previous?.status !== visit.status) {
      this.adjustStats(visit, -1);
    }
  }

  protected onOwnerRegistered(owner: Owner): void {
    this.changesApplied++;
    const known = this.owners().some((existing) => existing.id === owner.id);
    this.owners.update((owners) =>
      upsert(owners, owner).sort(
        (a, b) => a.lastName.localeCompare(b.lastName) || a.firstName.localeCompare(b.firstName),
      ),
    );
    if (!known) {
      this.stats.update(
        (stats) =>
          stats && { ...stats, owners: stats.owners + 1, pets: stats.pets + owner.pets.length },
      );
    }
  }

  /**
   * Keeps the totals in step with /api/stats, which counts today's visits that aren't cancelled and
   * scheduled visits that haven't started yet, so closing a visit that already started leaves
   * "upcoming" unchanged.
   */
  private adjustStats(visit: Visit, delta: 1 | -1): void {
    const isToday = visit.startsAt.startsWith(isoDate(new Date()));
    const isUpcoming = parseLocal(visit.startsAt) >= new Date();
    this.stats.update(
      (stats) =>
        stats && {
          ...stats,
          upcomingVisits: stats.upcomingVisits + (isUpcoming ? delta : 0),
          visitsToday: stats.visitsToday + (isToday && visit.status !== 'COMPLETED' ? delta : 0),
        },
    );
  }
}
