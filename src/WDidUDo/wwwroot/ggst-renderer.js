/**
 * WDidUDo — Authentic Guilty Gear -Strive- Virtual Controller Renderer
 *
 * Faithfully reproduces GGST's in-game Virtual Controller visual presentation:
 * - Translucent frosted rounded panel (opacity & scale configurable)
 * - Left: Convex pillow-square 8-way gate with 8 perimeter dots (7,8,9,4,6,1,2,3)
 *         + flat rounded vertex-to-vertex polyline trail (purple -> magenta -> crimson-red)
 *         + glossy 3D orange-red arcade ball-top (with optional authentic Dash runner overlay)
 * - Right: Exact 9 GGST buttons in 4+4+1 grid (P, K, S, HS / D, Dash, RC, Taunt / FD)
 *          with crisp white active ring & vivid glyph highlight when pressed
 *
 * Optimized for 60fps-locked fighting games:
 * - Instant (0ms) event-driven ball & button update on WebSocket message
 * - 60fps-paced pooled SVG trail decay loop that automatically sleeps at 0% CPU when idle
 */
(function (global) {
  'use strict';

  const LOGICAL_WIDTH = 448;
  const LOGICAL_HEIGHT = 204;
  const MAX_TRAIL_SEGMENTS = 24;
  const MIN_TRAIL_FRAME_MS = 16.0; // Lock trail decay to 60fps matching GGST

  // Gate center and pillowed-square vertex coordinates (numpad 1..9)
  const GX = 104;
  const GY = 102;
  const CORNER = 66; // diagonal reach (1, 3, 7, 9)
  const EDGE = 76;   // cardinal reach (2, 4, 6, 8) -> creates authentic convex pillow bow

  const DIR_POS = {
    7: { x: GX - CORNER, y: GY - CORNER },
    8: { x: GX,          y: GY - EDGE   },
    9: { x: GX + CORNER, y: GY - CORNER },
    4: { x: GX - EDGE,   y: GY          },
    5: { x: GX,          y: GY          },
    6: { x: GX + EDGE,   y: GY          },
    1: { x: GX - CORNER, y: GY + CORNER },
    2: { x: GX,          y: GY + EDGE   },
    3: { x: GX + CORNER, y: GY + CORNER },
  };

  // Exact GGST 4 + 4 + 1 arcade button layout and authentic colors
  const BUTTON_DEFS = [
    // Row 1
    { id: 'P',     x: 234, y: 54,  color: '#A55EEA', activeColor: '#D6A8FF', type: 'text',   label: 'P'  },
    { id: 'K',     x: 288, y: 54,  color: '#2E9BFF', activeColor: '#8AD0FF', type: 'text',   label: 'K'  },
    { id: 'S',     x: 342, y: 54,  color: '#19B573', activeColor: '#69F5B5', type: 'text',   label: 'S'  },
    { id: 'HS',    x: 396, y: 54,  color: '#DC2626', activeColor: '#FF7070', type: 'text',   label: 'HS' },
    // Row 2
    { id: 'D',     x: 234, y: 108, color: '#EA7B15', activeColor: '#FFB866', type: 'text',   label: 'D'  },
    { id: 'Dash',  x: 288, y: 108, color: '#B4B9C2', activeColor: '#FFFFFF', type: 'dash'                },
    { id: 'RC',    x: 342, y: 108, color: '#D81B60', activeColor: '#FF6DA3', type: 'text',   label: 'RC' },
    { id: 'Taunt', x: 396, y: 108, color: '#C2B854', activeColor: '#FFF380', type: 'taunt'               },
    // Row 3
    { id: 'FD',    x: 234, y: 162, color: '#279960', activeColor: '#6CF2A8', type: 'shield'              },
  ];

  const SVG_NS = 'http://www.w3.org/2000/svg';

  function el(tag, attrs) {
    const node = document.createElementNS(SVG_NS, tag);
    if (attrs) {
      for (const [k, v] of Object.entries(attrs)) {
        node.setAttribute(k, String(v));
      }
    }
    return node;
  }

  function lerp(a, b, t) {
    return a + (b - a) * t;
  }

  /**
   * Authentic GGST trail color interpolation:
   * ageRatio = 0 (newest, right behind ball) -> bright crimson-red (#EC0022)
   * ageRatio = 0.5 (mid) -> rich magenta (#C00054)
   * ageRatio = 1.0 (oldest tail) -> deep purple (#8C008E)
   */
  function trailColor(ageRatio) {
    const t = Math.max(0, Math.min(1, ageRatio));
    let r, b;
    if (t < 0.5) {
      const k = t * 2;
      r = Math.round(lerp(236, 192, k));
      b = Math.round(lerp(34, 84, k));
    } else {
      const k = (t - 0.5) * 2;
      r = Math.round(lerp(192, 140, k));
      b = Math.round(lerp(84, 142, k));
    }
    return `rgb(${r},0,${b})`;
  }

  function buildGatePath() {
    const p7 = DIR_POS[7], p8 = DIR_POS[8], p9 = DIR_POS[9];
    const p6 = DIR_POS[6], p3 = DIR_POS[3], p2 = DIR_POS[2];
    const p1 = DIR_POS[1], p4 = DIR_POS[4];
    const cTopY = 2 * p8.y - 0.5 * (p7.y + p9.y);
    const cRightX = 2 * p6.x - 0.5 * (p9.x + p3.x);
    const cBotY = 2 * p2.y - 0.5 * (p3.y + p1.y);
    const cLeftX = 2 * p4.x - 0.5 * (p1.x + p7.x);

    return [
      `M ${p7.x} ${p7.y}`,
      `Q ${GX} ${cTopY} ${p9.x} ${p9.y}`,
      `Q ${cRightX} ${GY} ${p3.x} ${p3.y}`,
      `Q ${GX} ${cBotY} ${p1.x} ${p1.y}`,
      `Q ${cLeftX} ${GY} ${p7.x} ${p7.y}`,
      'Z'
    ].join(' ');
  }

  function buildDashIcon(color, cx, cy, scale) {
    const g = el('g', {
      transform: `translate(${cx},${cy}) scale(${scale})`,
      fill: color,
      stroke: color,
      'stroke-linecap': 'round',
      'stroke-linejoin': 'round'
    });
    g.appendChild(el('circle', { cx: 4, cy: -8.5, r: 3.1, stroke: 'none' }));
    g.appendChild(el('path', { d: 'M 2.5 -4.5 L -1.5 2', fill: 'none', 'stroke-width': 3.2 }));
    g.appendChild(el('path', { d: 'M -6.5 -2 L -1.5 -5 L 2 -4 L 7.5 -2.5', fill: 'none', 'stroke-width': 2.3 }));
    g.appendChild(el('path', { d: 'M -1.5 2 L 4.5 3.5 L 2.2 10', fill: 'none', 'stroke-width': 2.7 }));
    g.appendChild(el('path', { d: 'M -1.5 2 L -6.5 6.8 L -9.5 10.2', fill: 'none', 'stroke-width': 2.6 }));
    g.appendChild(el('line', { x1: -11, y1: -3.5, x2: -7.5, y2: -3.5, 'stroke-width': 1.4, opacity: 0.75 }));
    g.appendChild(el('line', { x1: -12, y1: 1.5, x2: -8.5, y2: 1.5, 'stroke-width': 1.4, opacity: 0.75 }));
    return g;
  }

  function buildTauntIcon(color, cx, cy) {
    const g = el('g', { transform: `translate(${cx},${cy})` });
    g.appendChild(el('circle', {
      cx: 0, cy: 0, r: 14,
      fill: 'none', stroke: color, 'stroke-width': 2
    }));
    g.appendChild(el('circle', { cx: -5.2, cy: -3.4, r: 3.4, fill: 'none', stroke: color, 'stroke-width': 1.8 }));
    g.appendChild(el('circle', { cx: -5.0, cy: -3.2, r: 1.3, fill: color }));
    g.appendChild(el('circle', { cx: 5.4, cy: -3.8, r: 4.0, fill: 'none', stroke: color, 'stroke-width': 1.8 }));
    g.appendChild(el('circle', { cx: 5.1, cy: -3.6, r: 1.4, fill: color }));
    g.appendChild(el('path', {
      d: 'M -6.2 3.2 Q 0 5.5 6.2 3.2',
      fill: 'none', stroke: color, 'stroke-width': 1.8, 'stroke-linecap': 'round'
    }));
    g.appendChild(el('path', {
      d: 'M -3.2 4.3 L -3.2 8.2 Q 0 11.4 3.2 8.2 L 3.2 4.3 Z',
      fill: color, stroke: color, 'stroke-width': 1.0, 'stroke-linejoin': 'round'
    }));
    g.appendChild(el('line', {
      x1: 0, y1: 4.5, x2: 0, y2: 8.4,
      stroke: '#151518', 'stroke-width': 1.2, 'stroke-linecap': 'round'
    }));
    return g;
  }

  function buildShieldIcon(color, cx, cy) {
    const g = el('g', { transform: `translate(${cx},${cy})` });
    g.appendChild(el('path', {
      d: 'M 0 -13 L 10.5 -9.5 L 10.5 -0.8 C 10.5 6.2 5.4 10.8 0 13.4 C -5.4 10.8 -10.5 6.2 -10.5 -0.8 L -10.5 -9.5 Z',
      fill: color,
      stroke: color,
      'stroke-width': 1.2,
      'stroke-linejoin': 'round'
    }));
    return g;
  }

  class GgstControllerRenderer {
    constructor(container, options = {}) {
      this.container = container;
      this.config = Object.assign({
        panelOpacity: 0.48,
        scale: 1.0,
        trailDurationMs: 320,
        showStickTrail: true,
        showDashOnBall: true
      }, options);

      this.currentDir = 5;
      this.lastSequence = -1;
      this.activeButtons = new Set();
      this.trailSegments = [];
      this.trailLinePool = [];
      this.trailOriginDot = null;
      this.rafId = null;
      this.lastTrailFrameAt = 0;
      this.destroyed = false;
      this.buttonNodes = new Map();
      this._tickBound = (now) => this._tick(now);

      this._buildDom();
    }

    _buildDom() {
      this.container.innerHTML = '';

      this.wrapper = document.createElement('div');
      this.wrapper.className = 'ggst-widget-root';
      this.wrapper.style.position = 'relative';
      this.wrapper.style.display = 'inline-block';
      this.wrapper.style.transformOrigin = 'top left';
      this.wrapper.style.userSelect = 'none';

      const uid = 'ggst_' + Math.random().toString(36).slice(2, 8);
      this.uid = uid;

      const svg = el('svg', {
        viewBox: `0 0 ${LOGICAL_WIDTH} ${LOGICAL_HEIGHT}`,
        width: LOGICAL_WIDTH,
        height: LOGICAL_HEIGHT,
        style: 'display:block; overflow:visible;'
      });
      this.svg = svg;

      const defs = el('defs');

      const ballGrad = el('radialGradient', { id: `${uid}_ball`, cx: '34%', cy: '30%', r: '68%', fx: '30%', fy: '26%' });
      ballGrad.appendChild(el('stop', { offset: '0%',   'stop-color': '#FFFFFF' }));
      ballGrad.appendChild(el('stop', { offset: '16%',  'stop-color': '#FF9966' }));
      ballGrad.appendChild(el('stop', { offset: '42%',  'stop-color': '#E8360E' }));
      ballGrad.appendChild(el('stop', { offset: '78%',  'stop-color': '#A81800' }));
      ballGrad.appendChild(el('stop', { offset: '100%', 'stop-color': '#5E0800' }));
      defs.appendChild(ballGrad);

      const btnGrad = el('radialGradient', { id: `${uid}_btn`, cx: '40%', cy: '32%', r: '72%' });
      btnGrad.appendChild(el('stop', { offset: '0%',   'stop-color': '#2B2B30' }));
      btnGrad.appendChild(el('stop', { offset: '75%',  'stop-color': '#151518' }));
      btnGrad.appendChild(el('stop', { offset: '100%', 'stop-color': '#0A0A0C' }));
      defs.appendChild(btnGrad);

      const shadow = el('filter', { id: `${uid}_shadow`, x: '-25%', y: '-25%', width: '150%', height: '150%' });
      shadow.appendChild(el('feDropShadow', { dx: 0, dy: 2, stdDeviation: 1.8, 'flood-color': '#000000', 'flood-opacity': 0.55 }));
      defs.appendChild(shadow);

      const activeGlow = el('filter', { id: `${uid}_glow`, x: '-35%', y: '-35%', width: '170%', height: '170%' });
      activeGlow.appendChild(el('feDropShadow', { dx: 0, dy: 0, stdDeviation: 3.2, 'flood-color': '#FFFFFF', 'flood-opacity': 0.85 }));
      defs.appendChild(activeGlow);

      svg.appendChild(defs);

      // 1. Outer translucent light-grey rounded panel
      this.panelRect = el('rect', {
        x: 4, y: 4,
        width: LOGICAL_WIDTH - 8,
        height: LOGICAL_HEIGHT - 8,
        rx: 18, ry: 18,
        fill: `rgba(224, 224, 228, ${this.config.panelOpacity})`,
        stroke: 'rgba(255, 255, 255, 0.35)',
        'stroke-width': 1.2
      });
      svg.appendChild(this.panelRect);

      // 2. Convex pillow-square 8-way restrictor gate
      const gatePathD = buildGatePath();
      svg.appendChild(el('path', {
        d: gatePathD,
        fill: 'rgba(122, 122, 126, 0.86)',
        stroke: '#2E2E33',
        'stroke-width': 4.8,
        'stroke-linejoin': 'round'
      }));
      svg.appendChild(el('path', {
        d: gatePathD,
        fill: 'none',
        stroke: '#D6D6DA',
        'stroke-width': 2.6,
        'stroke-linejoin': 'round'
      }));

      const gateDotsGroup = el('g', { class: 'gate-dots' });
      for (const d of [7, 8, 9, 4, 6, 1, 2, 3]) {
        const pt = DIR_POS[d];
        gateDotsGroup.appendChild(el('circle', {
          cx: pt.x, cy: pt.y, r: 5.4,
          fill: '#DCDCE0',
          stroke: '#3A3A40',
          'stroke-width': 1.3
        }));
      }
      svg.appendChild(gateDotsGroup);

      // 3. Pre-allocated SVG node pool for zero-churn 60fps trail rendering
      this.trailGroup = el('g', { class: 'stick-trail-layer' });
      this.trailOriginDot = el('circle', { style: 'display:none;' });
      this.trailGroup.appendChild(this.trailOriginDot);
      this.trailLinePool = [];
      for (let i = 0; i < MAX_TRAIL_SEGMENTS; i++) {
        const lineNode = el('line', {
          'stroke-linecap': 'round',
          style: 'display:none;'
        });
        this.trailLinePool.push(lineNode);
        this.trailGroup.appendChild(lineNode);
      }
      svg.appendChild(this.trailGroup);

      // 4. Glossy 3D orange-red arcade ball-top + optional Dash runner badge
      this.ballGroup = el('g', {
        transform: `translate(${GX}, ${GY})`,
        filter: `url(#${uid}_shadow)`
      });
      this.ballCircle = el('circle', {
        cx: 0, cy: 0, r: 21.5,
        fill: `url(#${uid}_ball)`,
        stroke: '#400A00',
        'stroke-width': 1.5
      });
      this.ballGroup.appendChild(this.ballCircle);

      this.ballDashOverlay = el('g', { style: 'display:none;' });
      this.ballDashOverlay.appendChild(el('circle', {
        cx: 0, cy: 0, r: 21.5,
        fill: 'rgba(20, 20, 24, 0.72)',
        stroke: '#FFFFFF',
        'stroke-width': 2.4
      }));
      this.ballDashOverlay.appendChild(buildDashIcon('#FFFFFF', 0, 0, 1.15));
      this.ballGroup.appendChild(this.ballDashOverlay);

      svg.appendChild(this.ballGroup);

      // 5. Right side: 9 GGST circular buttons (4 + 4 + 1)
      const btnLayer = el('g', { class: 'buttons-layer' });
      for (const def of BUTTON_DEFS) {
        const bg = el('g', {
          class: `ggst-btn ggst-btn-${def.id}`,
          'data-action': def.id
        });

        const baseCircle = el('circle', {
          cx: def.x, cy: def.y, r: 22.5,
          fill: `url(#${uid}_btn)`,
          stroke: '#060608',
          'stroke-width': 1.8,
          filter: `url(#${uid}_shadow)`
        });
        bg.appendChild(baseCircle);

        const innerRing = el('circle', {
          cx: def.x, cy: def.y, r: 20.6,
          fill: 'none',
          stroke: 'rgba(255,255,255,0.12)',
          'stroke-width': 1.1
        });
        bg.appendChild(innerRing);

        const tintCircle = el('circle', {
          cx: def.x, cy: def.y, r: 21.2,
          fill: def.color,
          opacity: 0
        });
        bg.appendChild(tintCircle);

        const activeRing = el('circle', {
          cx: def.x, cy: def.y, r: 22.8,
          fill: 'none',
          stroke: '#FFFFFF',
          'stroke-width': 2.8,
          opacity: 0,
          filter: `url(#${uid}_glow)`
        });
        bg.appendChild(activeRing);

        let glyphNode;
        if (def.type === 'text') {
          glyphNode = el('text', {
            x: def.x,
            y: def.y + (def.label.length > 1 ? 7.5 : 9),
            'text-anchor': 'middle',
            'font-family': '"Segoe UI", "Arial Narrow", "Roboto", sans-serif',
            'font-weight': def.label.length > 1 ? '600' : '500',
            'font-size': def.label.length > 1 ? '21.5' : '27',
            'letter-spacing': def.label.length > 1 ? '-0.8' : '0',
            fill: def.color
          });
          glyphNode.textContent = def.label;
          bg.appendChild(glyphNode);
        } else if (def.type === 'dash') {
          glyphNode = buildDashIcon(def.color, def.x, def.y, 1.12);
          bg.appendChild(glyphNode);
        } else if (def.type === 'taunt') {
          glyphNode = buildTauntIcon(def.color, def.x, def.y);
          bg.appendChild(glyphNode);
        } else if (def.type === 'shield') {
          glyphNode = buildShieldIcon(def.color, def.x, def.y);
          bg.appendChild(glyphNode);
        }

        btnLayer.appendChild(bg);
        this.buttonNodes.set(def.id, {
          def,
          bg,
          baseCircle,
          tintCircle,
          activeRing,
          glyphNode,
          pressed: false
        });
      }
      svg.appendChild(btnLayer);

      this.wrapper.appendChild(svg);
      this.container.appendChild(this.wrapper);
      this.applyAppearance(this.config);
    }

    applyAppearance(appearance) {
      if (!appearance) return;
      Object.assign(this.config, appearance);

      const opacity = Math.max(0, Math.min(1, Number(this.config.panelOpacity ?? 0.48)));
      const scale = Math.max(0.5, Math.min(2.5, Number(this.config.scale ?? 1.0)));

      this.panelRect.setAttribute('fill', `rgba(224, 224, 228, ${opacity.toFixed(3)})`);
      this.panelRect.setAttribute('stroke', opacity <= 0.02 ? 'none' : `rgba(255, 255, 255, ${(opacity * 0.65).toFixed(3)})`);

      this.wrapper.style.transform = `scale(${scale})`;
      this.wrapper.style.width = `${LOGICAL_WIDTH}px`;
      this.wrapper.style.height = `${LOGICAL_HEIGHT}px`;

      if (!this.config.showStickTrail) {
        this._hideAllTrailNodes();
        this._stopLoop();
      } else if (this.trailSegments.length > 0) {
        this._renderTrail(performance.now());
        this._ensureLoop();
      }

      this._updateDashBall();
    }

    updateInputState(state) {
      if (!state) return;
      if (typeof state.sequence === 'number') {
        if (state.sequence < this.lastSequence) return;
        this.lastSequence = state.sequence;
      }

      const now = performance.now();
      const newDir = (state.direction >= 1 && state.direction <= 9) ? state.direction : 5;

      if (newDir !== this.currentDir) {
        this.trailSegments.push({
          fromDir: this.currentDir,
          toDir: newDir,
          createdAt: now
        });
        if (this.trailSegments.length > MAX_TRAIL_SEGMENTS) {
          this.trailSegments.splice(0, this.trailSegments.length - MAX_TRAIL_SEGMENTS);
        }
        this.currentDir = newDir;

        const pt = DIR_POS[newDir] || DIR_POS[5];
        this.ballGroup.setAttribute('transform', `translate(${pt.x}, ${pt.y})`);

        if (this.config.showStickTrail) {
          // Draw fresh segment immediately with 0ms delay, then run 60fps decay loop
          this.lastTrailFrameAt = now;
          this._renderTrail(now);
          this._ensureLoop();
        }
      }

      const activeSet = new Set(state.activeButtons || []);
      this.activeButtons = activeSet;

      for (const [id, entry] of this.buttonNodes.entries()) {
        const pressed = activeSet.has(id);
        if (entry.pressed !== pressed) {
          entry.pressed = pressed;
          this._applyButtonVisual(entry, pressed);
        }
      }

      this._updateDashBall();
    }

    _applyButtonVisual(entry, pressed) {
      const { def, tintCircle, activeRing, glyphNode } = entry;
      if (pressed) {
        tintCircle.setAttribute('opacity', def.id === 'Dash' ? '0.28' : '0.32');
        activeRing.setAttribute('opacity', '1');
        if (def.type === 'text') {
          glyphNode.setAttribute('fill', def.activeColor);
        } else if (def.type === 'dash') {
          glyphNode.setAttribute('fill', '#FFFFFF');
          glyphNode.setAttribute('stroke', '#FFFFFF');
        } else if (def.type === 'taunt') {
          glyphNode.querySelectorAll('*').forEach(ch => {
            if (ch.getAttribute('stroke') && ch.getAttribute('stroke') !== '#151518') ch.setAttribute('stroke', def.activeColor);
            if (ch.getAttribute('fill') && ch.getAttribute('fill') !== 'none') ch.setAttribute('fill', def.activeColor);
          });
        } else if (def.type === 'shield') {
          const p = glyphNode.querySelector('path');
          if (p) {
            p.setAttribute('fill', def.activeColor);
            p.setAttribute('stroke', '#FFFFFF');
          }
        }
      } else {
        tintCircle.setAttribute('opacity', '0');
        activeRing.setAttribute('opacity', '0');
        if (def.type === 'text') {
          glyphNode.setAttribute('fill', def.color);
        } else if (def.type === 'dash') {
          glyphNode.setAttribute('fill', def.color);
          glyphNode.setAttribute('stroke', def.color);
        } else if (def.type === 'taunt') {
          glyphNode.querySelectorAll('*').forEach(ch => {
            if (ch.getAttribute('stroke') && ch.getAttribute('stroke') !== '#151518') ch.setAttribute('stroke', def.color);
            if (ch.getAttribute('fill') && ch.getAttribute('fill') !== 'none') ch.setAttribute('fill', def.color);
          });
        } else if (def.type === 'shield') {
          const p = glyphNode.querySelector('path');
          if (p) {
            p.setAttribute('fill', def.color);
            p.setAttribute('stroke', def.color);
          }
        }
      }
    }

    _updateDashBall() {
      const showDash = Boolean(this.config.showDashOnBall) && this.activeButtons.has('Dash');
      this.ballDashOverlay.style.display = showDash ? 'inline' : 'none';
    }

    _hideAllTrailNodes() {
      this.trailOriginDot.style.display = 'none';
      for (let i = 0; i < this.trailLinePool.length; i++) {
        this.trailLinePool[i].style.display = 'none';
      }
    }

    _renderTrail(now) {
      const duration = Math.max(60, Number(this.config.trailDurationMs ?? 320));
      let writeIdx = 0;
      for (let i = 0; i < this.trailSegments.length; i++) {
        if ((now - this.trailSegments[i].createdAt) <= duration) {
          this.trailSegments[writeIdx++] = this.trailSegments[i];
        }
      }
      this.trailSegments.length = writeIdx;

      if (!this.config.showStickTrail || writeIdx === 0) {
        this._hideAllTrailNodes();
        return;
      }

      for (let i = 0; i < writeIdx; i++) {
        const seg = this.trailSegments[i];
        const ageRatio = Math.max(0, Math.min(1, (now - seg.createdAt) / duration));
        const pFrom = DIR_POS[seg.fromDir] || DIR_POS[5];
        const pTo = DIR_POS[seg.toDir] || DIR_POS[5];

        const strokeWidth = lerp(14.5, 3.5, Math.pow(ageRatio, 1.35));
        const color = trailColor(ageRatio);
        const opacity = ageRatio > 0.78 ? lerp(1.0, 0.0, (ageRatio - 0.78) / 0.22) : 1.0;
        const opacityStr = opacity.toFixed(3);

        const lineNode = this.trailLinePool[i];
        lineNode.setAttribute('x1', pFrom.x);
        lineNode.setAttribute('y1', pFrom.y);
        lineNode.setAttribute('x2', pTo.x);
        lineNode.setAttribute('y2', pTo.y);
        lineNode.setAttribute('stroke', color);
        lineNode.setAttribute('stroke-width', strokeWidth.toFixed(2));
        lineNode.setAttribute('opacity', opacityStr);
        lineNode.style.display = 'inline';

        if (i === 0) {
          this.trailOriginDot.setAttribute('cx', pFrom.x);
          this.trailOriginDot.setAttribute('cy', pFrom.y);
          this.trailOriginDot.setAttribute('r', (strokeWidth * 0.68).toFixed(2));
          this.trailOriginDot.setAttribute('fill', color);
          this.trailOriginDot.setAttribute('opacity', opacityStr);
          this.trailOriginDot.style.display = 'inline';
        }
      }

      for (let i = writeIdx; i < MAX_TRAIL_SEGMENTS; i++) {
        this.trailLinePool[i].style.display = 'none';
      }
    }

    _ensureLoop() {
      if (this.destroyed || this.rafId !== null) return;
      this.rafId = requestAnimationFrame(this._tickBound);
    }

    _stopLoop() {
      if (this.rafId !== null) {
        cancelAnimationFrame(this.rafId);
        this.rafId = null;
      }
    }

    _tick(now) {
      this.rafId = null;
      if (this.destroyed || !this.config.showStickTrail) {
        return;
      }

      if ((now - this.lastTrailFrameAt) >= MIN_TRAIL_FRAME_MS) {
        this.lastTrailFrameAt = now;
        this._renderTrail(now);
      }

      if (this.trailSegments.length > 0) {
        this.rafId = requestAnimationFrame(this._tickBound);
      }
    }

    destroy() {
      this.destroyed = true;
      this._stopLoop();
    }
  }

  global.GgstControllerRenderer = GgstControllerRenderer;
  global.GGST_LOGICAL_SIZE = { width: LOGICAL_WIDTH, height: LOGICAL_HEIGHT };
})(window);
