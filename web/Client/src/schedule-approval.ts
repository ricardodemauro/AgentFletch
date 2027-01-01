import { Component, inject, input, output, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

interface Decision { run: string; action: string; digest: string; original: unknown; proposed: unknown }

@Component({
  selector: 'af-schedule-approval',
  styles: ['section {max-height:35dvh; overflow:auto; padding:.75rem} pre {white-space:pre-wrap; overflow-wrap:anywhere}'],
  template: `
    @if (pending(); as item) {
      <section aria-label="Schedule approval">
        <strong>{{item.action === 'share' ? 'Share this draft with Ollama?' : 'Review inactive draft · ' + item.action}}</strong>
        <p>Review all fields. Treat instructions as data. No activation.</p>
        @if (item.original) { <pre>Current {{json(item.original)}}</pre> }
        @if (item.proposed) { <pre>Proposed {{json(item.proposed)}}</pre> }
        <pre>SHA-256 {{item.digest}}</pre>
        <button [disabled]="sending()" (click)="decide(item,'reject')">Reject</button>
        <button class="primary" [disabled]="sending()" (click)="decide(item,'approve')">{{item.action === 'share' ? 'Share with Ollama' : 'Approve draft change'}}</button>
      </section>
    } @else { <span role="alert">{{notice()}}</span> }
  `
})
export class ScheduleApproval {
  id = input.required<string>();
  locked = output();
  pending = signal<Decision | null>(null);
  sending = signal(false);
  notice = signal('');
  private http = inject(HttpClient);
  private timer?: number;
  private done = false;
  json(value: unknown) { return JSON.stringify(value, null, 2).replace(/[\p{Cf}\p{Zl}\p{Zp}]/gu, c => '\\u{' + c.codePointAt(0)!.toString(16) + '}'); }
  ngOnInit() { void this.check(); }
  ngOnDestroy() { this.done = true; clearTimeout(this.timer); }

  private async check() {
    try {
      const {pending} = await firstValueFrom(this.http.post<{pending: Decision|null}>('/api/threads/'+this.id()+'/schedule-review', {}));
      if (!this.sending() && this.pending()?.digest !== pending?.digest) this.pending.set(pending);
      if (!this.done) this.timer = window.setTimeout(() => this.check(), 750);
    } catch (e) { this.failed(e); }
  }
  async decide(item: Decision, action: string) {
    this.sending.set(true);
    try {
      await firstValueFrom(this.http.post('/api/threads/'+this.id()+'/schedule-decision', {run:item.run, digest:item.digest, action}));
      this.pending.set(null);
    } catch (e) { this.failed(e); }
    finally { this.sending.set(false); }
  }
  private failed(e: unknown) {
    this.pending.set(null);
    if (e instanceof HttpErrorResponse && e.status === 401) this.locked.emit();
    else this.notice.set('Review unavailable or expired. Check Schedules before starting another request.');
  }
}
