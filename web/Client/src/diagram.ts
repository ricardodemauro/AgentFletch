// Parse an inert XML document, then paint validated primitives on a detached
// canvas. No string becomes HTML, an image URL, CSS, or a live SVG node.
export type Diagram = {pixels: HTMLCanvasElement; label: string; reason?: never} | {reason: string; pixels?: never; label?: never};

function requireValid(ok: unknown): asserts ok {
  if (!ok) throw new Error();
}

function number(value: string | null, min = -4096, max = 4096): number {
  requireValid(value && /^-?(?:\d{1,5}(?:\.\d{1,5})?|\.\d{1,5})$/.test(value));
  const n = Number(value);
  requireValid(n >= min && n <= max);
  return n;
}

function values(value: string | null) {
  requireValid(value && value.length <= 1024 && !/[^0-9., \t\r\n-]/.test(value));
  return value.trim().split(/\s*,\s*|\s+/).map(v => number(v));
}

function attributes(el: Element, names: string) {
  const allowed = names.split(' ');
  for (const attr of el.attributes) requireValid(allowed.includes(attr.name));
}

function color(value: string) {
  requireValid(/^(?:#[a-f\d]{3}(?:[a-f\d]{3})?|black|white|gray|red|blue|green|orange|teal)$/i.test(value));
  return value;
}

// Explicit absolute commands only. Never let a permissive path parser draw a
// valid prefix and silently drop a malformed suffix.
function path(value: string | null) {
  requireValid(value && value.length <= 1024 && value.startsWith('M') && !/[^MLCQZ0-9., \t\r\n-]/.test(value));
  const parts = value.trim().split(/(?=[MLCQZ])/);
  requireValid(parts.length <= 64);
  for (const part of parts) {
    if (part.trim() === 'Z') continue;
    const count = part[0] === 'C' ? 6 : part[0] === 'Q' ? 4 : 2;
    requireValid(values(part.slice(1)).length === count);
  }
  return new Path2D(value);
}

export function diagram(source: string): Diagram {
  const unsupported = {reason: 'Check the SVG syntax. Use basic shapes, text and solid colors or local linear gradients only.'};
  if (new TextEncoder().encode(source).length > 8192)
    return {reason: 'Shorten the SVG to 8 KiB or less.'};
  // Reject declarations, DTDs, processing instructions and entity references
  // before parsing. Bound the tree even before checking its structure.
  if (/<(?!\/?(?:svg|title|defs|linearGradient|stop|g|rect|circle|ellipse|line|polygon|polyline|path|text)(?=[\s/>]))/u.test(source)
      || /&|[\u202a-\u202e\u2066-\u2069]/u.test(source) || source.split('<').length > 258)
    return unsupported;

  try {
    const doc = new DOMParser().parseFromString(source, 'image/svg+xml');
    const root = doc.documentElement;
    requireValid(root.tagName === 'svg' && doc.getElementsByTagName('*').length <= 128);
    attributes(root, 'xmlns viewBox width height');
    requireValid(!root.hasAttribute('xmlns') || root.namespaceURI === 'http://www.w3.org/2000/svg');
    const sized = root.hasAttribute('width') || root.hasAttribute('height');
    const w = sized ? number(root.getAttribute('width'), 1, 2048) : 0;
    const h = sized ? number(root.getAttribute('height'), 1, 2048) : 0;
    const box = root.hasAttribute('viewBox') ? values(root.getAttribute('viewBox')) : [0, 0, w, h];
    const [x, y, width, height] = box;
    requireValid(box.length === 4 && width >= 1 && height >= 1 && width <= 2048 && height <= 2048);
    const aspect = sized ? w / h : width / height;
    requireValid(aspect >= .25 && aspect <= 8);
    const canvas = document.createElement('canvas');
    canvas.width = Math.round(Math.min(1200, 650 * aspect));
    canvas.height = Math.round(canvas.width / aspect);
    const ctx = canvas.getContext('2d')!;
    const scale = Math.min(canvas.width / width, canvas.height / height);
    ctx.translate((canvas.width - width * scale) / 2, (canvas.height - height * scale) / 2);
    ctx.scale(scale, scale);
    ctx.translate(-x, -y);

    const gradients = new Map<string, [number,string][]>();
    const labels: string[] = [];
    let title = '';
    let painted = false;
    function elements(el: Element) {
      for (const child of el.childNodes)
        requireValid(child.nodeType === 1 || (child.nodeType === 3 && !child.textContent?.trim()));
      return el.children;
    }
    function definitions(defs: Element) {
      attributes(defs, '');
      for (const gradient of elements(defs)) {
        requireValid(gradient.tagName === 'linearGradient');
        attributes(gradient, 'id');
        const id = gradient.getAttribute('id');
        requireValid(id && /^[A-Za-z][\w-]{0,31}$/.test(id) && !gradients.has(id));
        const stops: [number,string][] = [];
        for (const stop of elements(gradient)) {
          requireValid(stop.tagName === 'stop' && !elements(stop).length);
          attributes(stop, 'offset stop-color');
          const raw = stop.getAttribute('offset') ?? '';
          const offset = raw.endsWith('%') ? number(raw.slice(0,-1), 0, 100)/100 : number(raw, 0, 1);
          requireValid(offset >= (stops.at(-1)?.[0] ?? 0));
          stops.push([offset, color(stop.getAttribute('stop-color') ?? 'black')]);
        }
        requireValid(stops.length >= 2 && stops.length <= 16);
        gradients.set(id, stops);
      }
    }

    function draw(el: Element, depth: number) {
      requireValid(depth <= 8);
      const attr = (key: string) => el.getAttribute(key);
      const at = (key: string) => number(attr(key) ?? '0');
      const size = (key: string) => number(attr(key), .001, 2048);
      if (el.tagName === 'g') {
        attributes(el, '');
        for (const child of elements(el)) draw(child, depth+1);
        return;
      }
      const fill = attr('fill') ?? 'black';
      const stroke = attr('stroke') ?? 'none';
      ctx.lineWidth = number(attr('stroke-width') ?? '1', .001, 64);
      if (stroke !== 'none') ctx.strokeStyle = color(stroke);
      let shape = new Path2D();
      let bounds: [number, number] | undefined;
      const paint = ' fill stroke stroke-width';
      if (el.tagName === 'text') {
        attributes(el, 'x y font-size text-anchor fill');
        const text = el.textContent?.trim();
        requireValid(!el.children.length && text && text.length <= 256);
        const anchor = attr('text-anchor') ?? 'start';
        requireValid(anchor === 'start' || anchor === 'middle' || anchor === 'end');
        ctx.textAlign = anchor === 'middle' ? 'center' : anchor === 'end' ? 'right' : 'left';
        ctx.font = number(attr('font-size') ?? '16', 1, 128) + 'px sans-serif';
        ctx.fillStyle = color(fill);
        ctx.fillText(text, at('x'), at('y'));
        labels.push(text);
        painted = true;
        return;
      }
      requireValid(!elements(el).length);
      switch (el.tagName) {
        case 'rect': {
          attributes(el, 'x y width height rx'+paint);
          const w = size('width'), h = size('height');
          const radius = number(attr('rx') ?? '0', 0, Math.min(w,h)/2);
          shape.roundRect(at('x'),at('y'),w,h,radius);
          bounds = [at('x'),w];
          break;
        }
        case 'circle':
        case 'ellipse': {
          const circle = el.tagName === 'circle';
          attributes(el, (circle ? 'cx cy r' : 'cx cy rx ry')+paint);
          const rx = size(circle ? 'r' : 'rx');
          shape.ellipse(at('cx'),at('cy'),rx,circle ? rx : size('ry'),0,0,Math.PI*2);
          bounds = [at('cx')-rx,rx*2];
          break;
        }
        case 'line':
          attributes(el, 'x1 x2 y1 y2'+paint);
          requireValid(stroke !== 'none');
          shape.moveTo(at('x1'),at('y1'));
          shape.lineTo(at('x2'),at('y2'));
          break;
        case 'polyline':
        case 'polygon': {
          attributes(el, 'points'+paint);
          const points = values(attr('points'));
          requireValid(points.length >= 4 && points.length <= 256 && points.length % 2 === 0);
          shape.moveTo(points[0],points[1]);
          for (let i=2; i<points.length; i+=2) shape.lineTo(points[i],points[i+1]);
          if (el.tagName === 'polygon') shape.closePath();
          break;
        }
        case 'path':
          attributes(el, 'd'+paint);
          shape = path(attr('d'));
          break;
        default: throw new Error();
      }
      if (fill !== 'none') {
        const ref = /^url\(#([A-Za-z][\w-]{0,31})\)$/.exec(fill);
        if (ref) {
          const stops = gradients.get(ref[1]);
          requireValid(stops && bounds);
          const ramp = ctx.createLinearGradient(bounds[0],0,bounds[0]+bounds[1],0);
          for (const [offset, shade] of stops) ramp.addColorStop(offset,shade);
          ctx.fillStyle = ramp;
        } else ctx.fillStyle = color(fill);
        ctx.fill(shape);
      }
      if (stroke !== 'none') ctx.stroke(shape);
      painted ||= fill !== 'none' || stroke !== 'none';
    }

    for (const el of elements(root)) {
      if (el.tagName === 'defs') definitions(el);
      else if (el.tagName === 'title') {
        attributes(el, '');
        requireValid(!title && !el.children.length && el.textContent && el.textContent.length <= 160);
        title = el.textContent.trim();
      } else draw(el,1);
    }
    requireValid(painted);
    return {pixels: canvas, label: title || labels.join(', ').slice(0,256) || 'SVG diagram. Source follows.'};
  } catch {
    return unsupported;
  }
}
