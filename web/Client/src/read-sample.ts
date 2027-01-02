import { Component, inject, input, output, signal, OnDestroy } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

interface Offer {
  nonce: string; revision: number; workspace: string; file: string; expiresUtc: string;
}

interface Review {
  nonce: string; revision: number; prompt: string; systemText: string; text: string; file: string;
  endpoint: string; model: { tag: string; digest: string | null }; digest: string; expiresUtc: string; disclosure: string;
}

@Component({
  selector: 'af-read-sample',
  template: `
    @if (agent(); as selected) {
      @if (selected.adapter) {
        <p>{{selected.destination}} · Reviewed tool calls. File sharing needs separate approval. Charges may apply.</p>
      }
      <label>Question for {{selected.name}}
        <input aria-label="README question" maxlength="512" autocomplete="off" [disabled]="busy()"
          [value]="question()" (input)="question.set($any($event.target).value)">
      </label>
    }
    <button [disabled]="busy() || (agent() && !question().trim())" (click)="prepare(panel)">{{agent()?.adapter ? 'Review Ollama Cloud read' : agent() ? 'Review README access' : 'Review sample README'}}</button>
    <dialog #panel [attr.aria-label]="agent() ? 'README permissions' : 'One synthetic read'" (keydown.escape)="$event.stopPropagation()"
        (cancel)="$event.preventDefault(); cancel(panel)">
      @if (agent(); as selected) {
        <h2>{{selected.name}} · {{selected.alias}}/README.md</h2>
        <p>Selected provider · {{selected.destination}}</p>
      } @else {
        <h2>One synthetic read</h2>
        <p>Verifier · Scripted receiver · No real model</p>
      }
      @if (offer(); as scope) {
        <h3>1. Allow local access</h3>
        <p>{{agent()?.name || 'Verifier'}} revision {{scope.revision}} · Workspace {{scope.workspace}} · {{scope.file}}</p>
        <p>Allow a local preview and one read in this run. No other files or writes.
          Sharing requires a second decision. Expires {{scope.expiresUtc}}.</p>
        <button [disabled]="busy()" (click)="allowRead(scope)">Allow local read and preview</button>
      }
      @if (review(); as item) {
        <h3>2. Review sharing</h3>
        <p>Revision {{item.revision}} · {{item.model.tag}} · {{item.endpoint}}</p>
        <p>{{item.disclosure}}</p>
        <h3>System text</h3>
        <pre>{{item.systemText}}</pre>
        <h3>Question</h3>
        <p>{{item.prompt}}</p>
        <h3>{{item.file}} · one line ending in LF</h3>
        <pre>{{item.text}}</pre>
        <p>File SHA-256<br><code>{{item.digest}}</code></p>
        @if (item.model.digest) { <p>Model digest<br><code>{{item.model.digest}}</code></p> }
        <p>Expires {{item.expiresUtc}}</p>
        <label><input #consent type="checkbox" (change)="confirmed.set(consent.checked)" [disabled]="busy()"> I approve only this run and these data.</label>
        <button class="primary" [disabled]="!confirmed() || busy()" (click)="approve(panel, item)">Approve and run once</button>
      }
      <p aria-live="polite">{{message()}}</p>
      <button autofocus [disabled]="!review() && busy()" (click)="cancel(panel)">{{review() || offer() ? 'Cancel' : 'Close'}}</button>
    </dialog>
  `
})
export class ReadSample implements OnDestroy {
  agent = input<{id:string; binding:string; alias:string; adapter:string|null; workspace:string; name:string; destination:string} | null>(null);
  question = signal('');
  private get api() { return this.agent() ? '/api/read-once/' : '/api/read-sample/'; }
  private destroyed = false;
  ngOnDestroy() {
    this.destroyed = true;
    const pending = this.review() ?? this.offer();
    if (pending) this.http.post(this.api + 'cancel', {nonce:pending.nonce}).subscribe({error:() => {}});
  }
  generation = input.required<string>();
  completed = output<string>();
  expired = output<void>();
  offer = signal<Offer | null>(null);
  review = signal<Review | null>(null);
  confirmed = signal(false);
  busy = signal(false);
  message = signal('');
  private http = inject(HttpClient);


  private failed(error: unknown) {
    this.offer.set(null);
    this.review.set(null);
    if (error instanceof HttpErrorResponse && error.status === 401) this.expired.emit();
    else if (!this.review() && error instanceof HttpErrorResponse && error.url?.endsWith('/review')) this.message.set('Preview unavailable. Check the session and export. Use one private printable ASCII line ending in LF, up to 1024 bytes.');
    else this.message.set('No confirmed result. Check conversation history before starting another review. A pending review expires within two minutes.');
  }

  async prepare(panel: HTMLDialogElement) {
    this.confirmed.set(false);
    this.busy.set(true);
    this.message.set('Preparing review…');
    panel.showModal();
    panel.scrollTop = 0;
    try {
      const selected = this.agent();
      const body = selected ? {id:selected.id, binding:selected.binding, alias:selected.alias, adapter:selected.adapter, workspace:selected.workspace,
        question:this.question(), generation:this.generation()} : {generation:this.generation()};
      const offer = await firstValueFrom(this.http.post<Offer>(this.api + 'access', body));
      if (this.destroyed) { await firstValueFrom(this.http.post(this.api + 'cancel', {nonce:offer.nonce})); return; }
      this.offer.set(offer);
      this.message.set('');
    } catch (e) { this.failed(e); }
    finally { this.busy.set(false); }
  }

  async allowRead(scope: Offer) {
    if (this.busy() || this.offer() !== scope) return;
    this.busy.set(true);
    this.message.set('Reading locally…');
    try {
      const review = await firstValueFrom(this.http.post<Review>(this.api + 'review', { nonce: scope.nonce, allowRead: true }));
      if (this.destroyed) { await firstValueFrom(this.http.post(this.api + 'cancel', {nonce:review.nonce})); return; }
      this.review.set(review);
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
      const result = await firstValueFrom(this.http.post<{id: string}>(this.api + 'approve', { nonce: review.nonce, consent: true }));
      if (this.destroyed || this.review() !== review) return;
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
