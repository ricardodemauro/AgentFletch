import { Component, ElementRef, viewChild, inject, input, model, output, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

interface Review {
  snapshot: string;
  owner: string;
  phase: 'Working' | 'Paused' | 'Ready' | 'Blocked';
  steps: {owner: string; status: string; request: string | null; result: string | null}[];
  canQueue: boolean;
  taskId?: string;
  status?: string;
  available?: boolean;
  delivered?: boolean;
  canNote?: boolean;
  canAbort?: boolean;
  canCancel?: boolean;
  canDrain?: boolean;
  queued: string | null;
}

@Component({ selector: 'af-review', templateUrl: './review.html' })
export class ReviewPanel {
  linked = input(false);
  keepOpen = signal(false);
  validCount() { return /^[1-9][0-9]{0,2}$/.test(this.draft().trim()); }

  id = input.required<string>();
  draft = model.required<string>();
  uncertain = model.required<boolean>();
  mark = output<boolean>();
  denied = output();
  locked = output();
  review = signal<Review | null>(null);
  sending = signal(false);
  offline = signal(false);
  notice = signal('');
  private timeline = viewChild.required<ElementRef<HTMLElement>>('timeline');
  private http = inject(HttpClient);
  private timer?: number;
  private epoch = 0;

  private path() { return '/api/threads/' + this.id() + (this.linked() ? '/plan' : '/review'); }

  ngOnInit() { void this.read(); }

  ngOnDestroy() {
    ++this.epoch;
    clearTimeout(this.timer);
  }

  private deniedAccess(error: unknown) {
    if (!(error instanceof HttpErrorResponse)) return false;
    if (error.status === 401) this.locked.emit();
    else if (error.status === 404) this.denied.emit();
    else return false;
    return true;
  }

  // Refresh the authorized projection only. A lost acknowledgement never
  // schedules a second POST, even if the old snapshot is still current.
  private async read() {
    const ticket = ++this.epoch;
    try {
      const view = await firstValueFrom(this.http.get<Review>(this.path(), {timeout: 8000}));
      if (ticket !== this.epoch) return;
      const list = this.timeline().nativeElement;
      const old = this.review();
      const follow = !old || list.scrollHeight - list.clientHeight - list.scrollTop < 60;
      this.review.set(view);
      if (follow && old?.snapshot !== view.snapshot)
        requestAnimationFrame(() => { list.scrollTop = list.scrollHeight; });
      this.offline.set(false);
    } catch (error) {
      if (ticket !== this.epoch || this.deniedAccess(error)) return;
      this.offline.set(true);
    }
    this.timer = window.setTimeout(() => this.read(),
      !this.offline() && (this.review()?.phase === 'Working' || (this.linked() && this.review()?.phase === 'Paused')) ? 350 : 2500);
  }

  checked() {
    this.mark.emit(false);
    this.uncertain.set(false);
  }

  async act(action: 'prompt' | 'follow-up' | 'clear' | 'drain' | 'wait' | 'continue' | 'note' | 'abort' | 'cancel') {
    const view = this.review();
    if (!view || this.sending() || this.offline() || this.uncertain()) return;
    const message = ['prompt', 'follow-up', 'wait', 'continue', 'note'].includes(action) ? this.draft().trim() : undefined;
    if (message === '') return;
    clearTimeout(this.timer);
    const ticket = ++this.epoch;
    this.sending.set(true);
    this.mark.emit(true);
    this.notice.set('');
    try {
      await firstValueFrom(this.http.post(this.path() + '/' + action,
        {snapshot: view.snapshot, message, taskId: action === 'cancel' ? view.taskId : undefined}, {timeout: 10000}));
      if (ticket !== this.epoch) return;
      if (message) this.draft.set('');
      this.checked();
    } catch (error) {
      if (ticket !== this.epoch || this.deniedAccess(error)) return;
      if (error instanceof HttpErrorResponse && error.status === 409) {
        this.checked();
        this.notice.set('The thread changed. Check the updated timeline before continuing.');
      } else this.uncertain.set(true);
    }
    if (ticket !== this.epoch) return;
    await this.read();
    this.sending.set(false);
  }
}
