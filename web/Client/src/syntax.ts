export interface Span { tone: string; text: string }
interface Job { label: string; source: string; done: (spans: Span[]) => void }

// One bounded queue per page. Never run grammar regexes on the UI thread.
const jobs: Job[] = [];
let running = false;
function next() {
  const job = jobs[0];
  if (running || !job) return;
  running = true;
  let worker: Worker | undefined;
  function finish(spans?: Span[]) {
    if (jobs[0] !== job) return;
    clearTimeout(timer);
    worker?.terminate();
    jobs.shift();
    running = false;
    if (spans) job.done(spans);
    next();
  }
  const timer = setTimeout(finish, 1500);
  try {
    worker = new Worker(new URL('./syntax.worker', import.meta.url), {type: 'module'});
    worker.onmessage = event => finish(event.data);
    worker.onerror = () => finish();
    worker.postMessage({label: job.label, source: job.source});
  } catch { finish(); }
}

export function highlight(job: Job) {
  if (jobs.length >= 16) return;
  jobs.push(job);
  next();
  return () => {
    const index = jobs.indexOf(job);
    if (index > 0) jobs.splice(index,1);
    else if (index === 0) job.done = () => {};
  };
}
