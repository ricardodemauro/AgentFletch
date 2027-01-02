import { Component, inject, input, output, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

interface Offer {
  nonce: string; revision: number; workspace: string; file: string; expiresUtc: string;
}

interface Review {
  nonce: string; revision: number; prompt: string; systemText: string; text: string; file: string;
  model: { tag: string; digest: string }; digest: string; expiresUtc: string; disclosure: string;
}

@Component({
  selector: 'af-read-sample',
  template: `
    <button [disabled]="busy()" (click)="prepare(panel)">Review sample README</button>
    <dialog #panel aria-labelledby="sample-title" (keydown.escape)="$event.stopPropagation()"
        (cancel)="$event.preventDefault(); cancel(panel)">
      <h2 id="sample-title">One synthetic read</h2>
      <p>Verifier · Scripted receiver · No real model</p>
      @if (offer(); as scope) {
        <h3>1. Allow local access</h3>
        <p>Verifier revision {{scope.revision}} · Workspace {{scope.workspace}} · {{scope.file}}</p>
        <p>Allow a local preview and one read in this run. No other files or writes.
          Sharing requires a second decision. Expires {{scope.expiresUtc}}.</p>
        <button [disabled]="busy()" (click)="allowRead(scope)">Allow local read and preview</button>
      }
      @if (review(); as item) {
        <h3>2. Review sharing</h3>
        <p>Revision {{item.revision}} · {{item.model.tag}} · http://127.0.0.1:11434/v1/chat/completions</p>
        <p>{{item.disclosure}}</p>
        <h3>System text</h3>
        <pre>{{item.systemText}}</pre>
        <h3>Question</h3>
        <p>{{item.prompt}}</p>
        <h3>{{item.file}} · one line ending in LF</h3>
        <pre>{{item.text}}</pre>
        <p>File SHA-256<br><code>{{item.digest}}</code></p>
        <p>Model digest<br><code>{{item.model.digest}}</code></p>
        <p>Expires {{item.expiresUtc}}</p>
        <label><input #consent type="checkbox" (change)="confirmed.set(consent.checked)" [disabled]="busy()"> I approve only this run and these data.</label>
        <button class="primary" [disabled]="!confirmed() || busy()" (click)="approve(panel, item)">Approve and run once</button>
      }
      <p aria-live="polite">{{message()}}</p>
      <button autofocus [disabled]="!review() && busy()" (click)="cancel(panel)">{{review() || offer() ? 'Cancel' : 'Close'}}</button>
    </dialog>
  `
})
export class ReadSample {
  generation = input.required<string>();
  completed = output<string>();
  expired = output<void>();
  offer = signal<Offer | null>(null);
  review = signal<Review | null>(null);
  confirmed = signal(false);
  busy = signal(false);
  message = signal('');
  private http = inject(HttpClient);
  private readonly api = '/api/read-sample/';

  private failed(error: unknown) {
    this.offer.set(null);
    this.review.set(null);
    if (error instanceof HttpErrorResponse && error.status === 401) this.expired.emit();
    else this.message.set('No confirmed result. Check conversation history before starting another review. A pending review expires within two minutes.');
  }

  async prepare(panel: HTMLDialogElement) {
    this.confirmed.set(false);
    this.busy.set(true);
    this.message.set('Preparing review…');
    panel.showModal();
    panel.scrollTop = 0;
    try {
      this.offer.set(await firstValueFrom(this.http.post<Offer>(this.api + 'access', { generation: this.generation() })));
      this.message.set('');
    } catch (e) { this.failed(e); }
    finally { this.busy.set(false); }
  }

  async allowRead(scope: Offer) {
    if (this.busy() || this.offer() !== scope) return;
    this.busy.set(true);
    this.message.set('Reading locally…');
    try {
      this.review.set(await firstValueFrom(this.http.post<Review>(this.api + 'review', { nonce: scope.nonce, allowRead: true })));
      this.offer.set(null);
      this.message.set('');
    } catch (e) { this.failed(e); }
    finally { this.busy.set(false); }
  }

  async approve(panel: HTMLDialogElement, review: Review) {
    if (!this.confirmed() || this.busy() || this.review() !== review) return;
    this.busy.set(true);
    this.message.set('Waiting for the result…');
    try {
      const result = await firstValueFrom(this.http.post<{id: string}>(this.api + 'approve', { review, consent: true }));
      if (this.review() !== review) return;
      this.review.set(null);
      panel.close();
      this.completed.emit(result.id);
    } catch (e) { if (this.review() === review) this.failed(e); }
    finally { this.busy.set(false); }
  }

  async cancel(panel: HTMLDialogElement) {
    if (this.busy() && !this.review()) return;
    const pending = this.review() ?? this.offer();
    if (!pending) { if (!this.busy()) panel.close(); return; }
    this.offer.set(null);
    this.review.set(null);
    this.message.set('Cancelling…');
    try {
      await firstValueFrom(this.http.post(this.api + 'cancel', { nonce: pending.nonce }));
      panel.close();
    } catch (e) { this.failed(e); }
  }
}
