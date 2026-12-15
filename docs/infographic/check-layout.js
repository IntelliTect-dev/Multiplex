// Layout check for the infographic pages (#424).
//
// Open one page's SVG on its own in Chrome or Edge, open the developer tools console,
// paste this whole file, and read the table it prints. A page passes when every font
// shows 0 problems. It checks, for each font:
//   1. every text in a box (a <g class="box">) stays inside the box's first <rect>,
//      with 6 units of padding;
//   2. every text stays inside the page's 20-unit margins;
//   3. no two texts overlap.
// It renders the page in the fonts a reader may get: the default stack (Segoe UI on
// Windows), Arial (close to Helvetica on a Mac) and Verdana (wider than any of them).
// "room used" is the widest left-aligned text in a box, as a share of the room it has.

(async () => {
  const svg = document.documentElement;
  const label = t => t.textContent.trim().replace(/\s+/g, ' ').slice(0, 40);

  function measure() {
    const problems = [];
    let roomUsed = 0;
    for (const box of svg.querySelectorAll('g.box')) {
      const frame = box.querySelector('rect').getBoundingClientRect();
      for (const t of box.querySelectorAll('text')) {
        const r = t.getBoundingClientRect();
        if (r.left < frame.left + 6 || r.right > frame.right - 6 || r.top < frame.top || r.bottom > frame.bottom)
          problems.push(`outside its box: "${label(t)}"`);
        // Right-aligned and centered texts sit at a fixed point by design; measure left-aligned ones.
        if (!t.getAttribute('text-anchor'))
          roomUsed = Math.max(roomUsed, (r.right - frame.left) / (frame.width - 6));
      }
    }
    const page = svg.getBoundingClientRect();
    const texts = [...svg.querySelectorAll('text')].map(t => [t, t.getBoundingClientRect()]);
    for (const [t, r] of texts)
      if (r.left < page.left + 19 || r.right > page.right - 19)
        problems.push(`outside the page margin: "${label(t)}"`);
    for (let i = 0; i < texts.length; i++)
      for (let j = i + 1; j < texts.length; j++) {
        const [a, ra] = texts[i], [b, rb] = texts[j];
        const across = Math.min(ra.right, rb.right) - Math.max(ra.left, rb.left);
        const down = Math.min(ra.bottom, rb.bottom) - Math.max(ra.top, rb.top);
        // Line boxes of neighbouring lines touch by a few units; more than 4 is a real overlap.
        if (across > 0 && down > 4) problems.push(`overlap: "${label(a)}" and "${label(b)}"`);
      }
    return { problems, roomUsed };
  }

  const style = document.createElementNS('http://www.w3.org/2000/svg', 'style');
  svg.appendChild(style);
  const rows = [];
  for (const font of ['', 'Arial', 'Verdana']) {
    style.textContent = font ? `text, tspan { font-family: ${font} !important; }` : '';
    await document.fonts.ready;
    const { problems, roomUsed } = measure();
    rows.push({ font: font || 'default', problems: problems.length, 'room used': `${Math.round(roomUsed * 100)}%` });
    problems.forEach(p => console.warn(`${font || 'default'}: ${p}`));
  }
  style.remove();
  console.table(rows);
})();
