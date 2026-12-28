import { Component, HostListener, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { HttpClient, HttpErrorResponse, provideHttpClient, withXsrfConfiguration } from '@angular/common/http';
import { bootstrapApplication } from '@angular/platform-browser';
import { firstValueFrom } from 'rxjs';

interface Thread { id: string; agentId: string; title: string; updated: string; status: string | null }
interface Message { role: 'user' | 'assistant'; content: {type: string; text: string}[] }
type Event =
  | { type: 'response'; command: string; success: boolean;
      data?: { messages?: Message[]; isStreaming?: boolean; pendingMessageCount?: number } }
  | { type: 'agent_start' | 'agent_settled' }
  | { type: 'message_end'; message: Message }
  | { type: 'message_update'; assistantMessageEvent: { type: string; delta?: string } };

@Component({
  selector: 'af-chat',
  imports: [DatePipe],
  templateUrl: './chat.html'
})
class Chat {
  private http = inject(HttpClient);
  private socket?: WebSocket;
  private generation = 0;
  admitting = signal(false);
  session = signal<'loading' | 'locked' | 'open'>('loading');
  agents = signal<string[]>([]);
  agent = signal('');
  threads = signal<Thread[]>([]);
  active = signal<Thread | undefined>(undefined);
  messages = signal<Message[]>([]);
  partial = signal('');
  draft = signal('');
  drawer = signal(false);
  state = signal<'Connecting' | 'Ready' | 'Working' | 'Disconnected' | 'Paused'>('Connecting');
  error = signal('');

  private sessions = new BroadcastChannel('owner');

  constructor() {
    this.sessions.onmessage = () => this.lock();
    void this.start();
  }

  private clear() {
    this.generation++;
    this.socket?.close();
    this.socket = undefined;
    this.messages.set([]);
    this.partial.set('');
    this.error.set('');
    this.admitting.set(false);
    this.active.set(undefined);
    this.drawer.set(false);
    this.state.set('Connecting');
  }

  private lock() {
    this.clear();
    this.threads.set([]);
    this.draft.set('');
    this.session.set('locked');
  }

  private async start() {
    const gen = this.generation;
    try {
      const info = await firstValueFrom(this.http.get<{authenticated: boolean}>('/api/session'));
      if (gen !== this.generation) return;
      if (!info.authenticated) return this.lock();
      const agents = await firstValueFrom(this.http.get<string[]>('/api/agents'));
      if (gen !== this.generation) return;
      this.agents.set(agents);
      this.session.set('open');
      await this.refresh(gen);
      if (gen === this.generation) this.route();
    } catch { if (gen === this.generation) { this.lock(); this.error.set('Cannot load the workspace. Refresh to reconnect.'); } }
  }

  async pair(code: string) {
    this.session.set('loading');
    try {
      await firstValueFrom(this.http.get('/api/session'));
      await firstValueFrom(this.http.post('/api/session', {code: code.trim()}));
      await this.start();
    } catch { this.lock(); this.error.set('Pairing failed. Check the current code and refresh.'); }
  }

  async logout() {
    try { await firstValueFrom(this.http.delete('/api/session')); this.sessions.postMessage('logout'); this.lock(); }
    catch { this.error.set('Sign out failed. Refresh to check your session.'); }
  }

  private async refresh(gen: number) {
    const list = await firstValueFrom(this.http.get<Thread[]>('/api/threads'));
    if (gen !== this.generation) return;
    this.threads.set(list);
    if (this.active()) {
      const current = list.find(t => t.id === this.active()?.id);
      if (!current) return this.lock();
      this.active.set(current);
    }
  }

  @HostListener('window:resize')
  resize() {
    if (window.innerWidth > 760) this.drawer.set(false);
  }

  @HostListener('window:popstate')
  route() {
    if (this.session() !== 'open') return;
    const id = location.pathname.split('/')[2];
    const thread = this.threads().find(t => t.id === id);
    this.select(thread, false);
    if (id && !thread) this.error.set('This conversation is unavailable. Start a new chat.');
  }

  select(thread?: Thread, navigate = true) {
    this.clear();
    this.draft.set('');
    this.agent.set(thread?.agentId ?? this.agents()[0]);
    if (navigate) history.pushState(null, '', thread ? '/t/' + thread.id : '/');
    if (thread) this.connect(thread);
    else this.state.set('Ready');
  }

  async send() {
    const message = this.draft().trim();
    if (!message || message.length > 4000 || this.admitting() || this.state() !== 'Ready') return;
    this.error.set('');
    this.state.set('Working');
    const gen = this.generation;
    if (!this.active()) {
      try {
        const thread = await firstValueFrom(this.http.post<Thread>('/api/threads', { agentId: this.agent() }));
        if (gen !== this.generation) return;
        history.pushState(null, '', '/t/' + thread.id);
        this.threads.update(list => [thread, ...list]);
        this.connect(thread, message);
      } catch (e) {
        if (gen !== this.generation) return;
        if (e instanceof HttpErrorResponse && e.status === 401) return this.lock();
        this.state.set('Ready');
        this.error.set('Could not confirm creation. Refresh before trying again.');
      }
    } else this.prompt(message);
  }

  private command(type: string, message?: string) {
    if (this.socket?.readyState !== WebSocket.OPEN) return this.socket?.close();
    this.socket.send(JSON.stringify({ id: crypto.randomUUID(), type, message }));
  }

  private prompt(message: string) {
    this.admitting.set(true);
    this.state.set('Working');
    this.command('prompt', message);
  }

  reconnect() {
    const thread = this.active();
    this.clear();
    if (thread) this.connect(thread);
    else void this.start();
  }

  private sync() {
    this.state.set('Connecting');
    this.command('get_messages');
    this.command('get_state');
  }

  private connect(thread: Thread, initial?: string) {
    this.active.set(thread);
    this.state.set('Connecting');
    const socket = this.socket = new WebSocket('wss://' + location.host + '/ws/' + thread.id);
    const gen = this.generation;
    socket.onopen = () => { if (gen === this.generation) this.sync(); };
    socket.onclose = async () => {
      if (gen !== this.generation) return;
      if (this.admitting()) this.draft.set('');
      this.admitting.set(false);
      this.state.set('Disconnected');
      this.partial.set('');
      if (!this.error()) this.error.set('Connection lost. Check saved messages before sending again.');
      try { await this.refresh(gen); }
      catch (e) { if (gen === this.generation && e instanceof HttpErrorResponse && e.status === 401) this.lock(); }
    };
    socket.onmessage = frame => {
      if (gen !== this.generation || socket.readyState !== WebSocket.OPEN) return;
      const event: Event = JSON.parse(frame.data);
      if (event.type === 'response') {
        if (event.command === 'prompt') {
          this.admitting.set(false);
          if (event.success) this.draft.set('');
        }
        if (!event.success) {
          if (event.command === 'prompt') {
            this.error.set('Message declined. Check the thread before sending.');
            this.sync();
          } else {
            this.error.set('Cannot load this conversation. Its history may exceed the stream limit.');
            socket.close();
          }
        } else if (event.command === 'get_messages') {
          this.messages.set(event.data!.messages!);
          this.partial.set('');
        } else if (event.command === 'get_state') {
          this.state.set(event.data!.isStreaming ? 'Working' : event.data!.pendingMessageCount ? 'Paused' : 'Ready');
          if (initial && this.state() === 'Ready') this.prompt(initial);
          initial = undefined;
        }
      } else if (event.type === 'agent_start') this.state.set('Working');
      else if (event.type === 'message_end' && event.message.role === 'user') {
        this.messages.update(list => [...list, event.message]);
      } else if (event.type === 'message_update' && event.assistantMessageEvent.type === 'text_delta') {
        this.partial.update(text => text + event.assistantMessageEvent.delta);
      } else if (event.type === 'agent_settled') {
        this.sync();
        void this.refresh(gen).catch(() => {
          if (gen === this.generation) this.error.set('Thread list out of date. Refresh to check.');
        });
      }
      requestAnimationFrame(() => {
        const log = document.querySelector('main');
        if (log) log.scrollTop = log.scrollHeight;
      });
    };
  }

  key(event: KeyboardEvent) {
    if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
      event.preventDefault();
      void this.send();
    }
  }
}

bootstrapApplication(Chat, { providers: [provideHttpClient(withXsrfConfiguration({
  cookieName: '__Host-XSRF-TOKEN', headerName: 'X-XSRF-TOKEN'
}))] });
