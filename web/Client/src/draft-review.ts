import { Component, inject, input, output, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

interface Snapshot { status: string; digest?: string; content?: string }

@Component({
  selector: 'af-draft-review',
  template: `
    <button class="primary" (click)="check(panel)">Review draft</button>
    <dialog #panel aria-labelledby="draft-heading" (close)="clear()">
      <div class="draft-controls">
        <h2 id="draft-heading">SKILL.md</h2>
        <button (click)="panel.close()" autofocus>Close</button>
      </div>
      <p>ddgs-docs · Inactive</p>
      <div aria-live="polite">
        @switch (result().status) {
          @case ('checking') { <p>Checking the file and write receipt…</p> }
          @case ('proposed') {
            <p><strong>Proposal only</strong> · Local Skill Author</p>
            <p>Matches the reviewed DDGS 9.16.1 template. No file created or checked in this chat.</p>
            <p>SHA-256 <code>{{result().digest}}</code></p>
          }
          @case ('validated') {
            <p><strong>Validated snapshot</strong> · Local Skill Author</p>
            <p>Matches this conversation’s write and the reviewed DDGS 9.16.1 template. Examples are synthetic. Later edits require a new check.</p>
            <p>SHA-256 <code>{{result().digest}}</code></p>
          }
          @case ('missing') { <p>The reserved draft is missing. Check whether it was moved.</p> }
          @case ('changed') { <p>The file changed since creation. Its digest no longer matches the receipt.</p> }
          @case ('invalid') { <p>The draft failed validation or its location is unsafe. Check the file and directory permissions.</p> }
          @case ('unconfirmed') { <p>No matching write receipt and reservation for this conversation.</p> }
          @case ('denied') { <p>Draft access unavailable. Check the operator grant and conversation.</p> }
          @default { <p>Could not verify the draft. Check the connection and host validator.</p> }
        }
      </div>
      <button class="recheck" [disabled]="result().status === 'checking'" (click)="check(panel)">Check again</button>
      @if (result().status === 'validated' || result().status === 'proposed') {
        <pre tabindex="0" aria-label="Draft source" [textContent]="result().content"></pre>
      }
    </dialog>`
})
export class DraftReview {
  id = input.required<string>();
  locked = output<void>();
  result = signal<Snapshot>({status: 'checking'});
  private http = inject(HttpClient);
  private ticket = 0;

  clear() {
    this.ticket++;
    this.result.set({status: 'checking'});
  }

  async check(panel: HTMLDialogElement) {
    this.clear();
    if (!panel.open) panel.showModal();
    const ticket = this.ticket;
    try {
      const snapshot = await firstValueFrom(this.http.post<Snapshot>(
        '/api/threads/' + this.id() + '/draft-review', null, {timeout: 10000}));
      if (ticket === this.ticket && panel.open) this.result.set(snapshot);
    } catch (e) {
      if (ticket !== this.ticket || !panel.open) return;
      if (e instanceof HttpErrorResponse && e.status === 401) return this.locked.emit();
      this.result.set({status: e instanceof HttpErrorResponse && e.status === 404 ? 'denied' : 'unavailable'});
    }
  }
}
