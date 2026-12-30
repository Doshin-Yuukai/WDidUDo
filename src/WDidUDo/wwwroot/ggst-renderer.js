/**
 * WDidUDo — Authentic Guilty Gear -Strive- Virtual Controller Renderer (OBS / Web Studio)
 *
 * 100% visual & animation parity with GGST's in-game Virtual Controller and native WPF overlay:
 * - Soft borderless translucent panel + crisp single-stroke pillow-square gate with 8 edge dots + center dot 5
 * - Multi-color stick trail (Crimson -> Magenta -> Purple -> Vivid Blue) welded 1:1 to the live red ball center
 * - Snappy 1-frame (18ms) ball micro-glide with subtle translucent motion-blur ghost marble
 * - All 9 buttons (P/K/S/HS/D/Dash/RC/Taunt/FD) mount directly ON the moving red stick ball-top when pressed,
 *   following the stick 1:1 across every direction transition (with automatic fallback when multiple buttons are held)
 * - Right-side 9 GGST buttons pop larger (1.22x) on press and squash-rebound (0.78x -> 1.0x) on release
 * - 60fps-paced zero-churn pooled SVG animation loop that sleeps at 0% CPU when idle
 */
(function (global) {
  'use strict';

  const LOGICAL_WIDTH = 448;
  const LOGICAL_HEIGHT = 204;
  const MAX_TRAIL_SEGMENTS = 10;
  const SUB_CHORDS = 3;
  // 14.0ms never drops 60Hz VSync (~16.67ms ± jitter) while throttling 120/144/240Hz monitors to ~60fps
  const MIN_FRAME_MS = 14.0;

  const BALL_GLIDE_MS = 18.0;
  const BALL_BADGE_POP_MS = 34.0;
  const BTN_PRESS_POP_MS = 34.0;
  const BTN_RELEASE_BOUNCE_MS = 125.0;
  const BTN_PRESSED_SCALE = 1.22;
  const BTN_RELEASE_MIN_SCALE = 0.78;

  // Gate center and pillowed-square vertex coordinates (numpad 1..9)
  const GX = 104;
  const GY = 102;
  const CORNER = 69;
  const EDGE = 79;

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

  // Authentic GGST 4 + 4 + 1 grid with deterministic chord tie-break priority
  const BUTTON_DEFS = [
    { id: 'P',     x: 242, y: 54,  color: '#A44CE0', activeColor: '#D69EFF', type: 'text',   prio: 5, label: 'P'  },
    { id: 'K',     x: 294, y: 54,  color: '#2E8EE0', activeColor: '#78CCFF', type: 'text',   prio: 6, label: 'K'  },
    { id: 'S',     x: 346, y: 54,  color: '#17A56E', activeColor: '#5CF2AF', type: 'text',   prio: 7, label: 'S'  },
    { id: 'HS',    x: 398, y: 54,  color: '#CC2222', activeColor: '#FF5E5E', type: 'text',   prio: 8, label: 'HS' },
    { id: 'D',     x: 242, y: 106, color: '#DC7818', activeColor: '#FFB057', type: 'text',   prio: 9, label: 'D'  },
    { id: 'Dash',  x: 294, y: 106, color: '#AEB4BE', activeColor: '#FFFFFF', type: 'dash',   prio: 1              },
    { id: 'RC',    x: 346, y: 106, color: '#CE1A62', activeColor: '#FF66A0', type: 'text',   prio: 4, label: 'RC' },
    { id: 'Taunt', x: 398, y: 106, color: '#BAB052', activeColor: '#FFF078', type: 'taunt',  prio: 2              },
    { id: 'FD',    x: 242, y: 158, color: '#26945C', activeColor: '#64F0A4', type: 'shield', prio: 3              },
  ];

  const SVG_NS = 'http://www.w3.org/2000/svg';
  const XLINK_NS = 'http://www.w3.org/1999/xlink';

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

  function clamp(v, lo, hi) {
    return v < lo ? lo : (v > hi ? hi : v);
  }

  // Pre-bake 32 static CSS RGB color strings (Crimson -> Magenta -> Purple -> Indigo -> Blue) for zero-alloc rendering
  const COLOR_STEPS = 32;
  const SPECTRUM_CSS = (function buildSpectrum() {
    const stops = [
      { pos: 0.00, r: 250, g: 0,  b: 34  },
      { pos: 0.30, r: 210, g: 0,  b: 98  },
      { pos: 0.60, r: 138, g: 0,  b: 172 },
      { pos: 0.84, r: 48,  g: 12, b: 240 },
      { pos: 1.00, r: 10,  g: 30, b: 255 }
    ];
    const table = new Array(COLOR_STEPS);
    for (let i = 0; i < COLOR_STEPS; i++) {
      const t = i / (COLOR_STEPS - 1);
      let s0 = stops[0], s1 = stops[stops.length - 1];
      for (let j = 0; j < stops.length - 1; j++) {
        if (t >= stops[j].pos && t <= stops[j + 1].pos) {
          s0 = stops[j];
          s1 = stops[j + 1];
          break;
        }
      }
      const span = Math.max(0.0001, s1.pos - s0.pos);
      const k = clamp((t - s0.pos) / span, 0, 1);
      const r = Math.round(lerp(s0.r, s1.r, k));
      const g = Math.round(lerp(s0.g, s1.g, k));
      const b = Math.round(lerp(s0.b, s1.b, k));
      table[i] = `rgb(${r},${g},${b})`;
    }
    return table;
  })();

  function getNodeColorPosition(hopsFromHead, totalSegments) {
    if (totalSegments <= 1) return 0.0;
    if (hopsFromHead <= 0) return 0.0;
    if (hopsFromHead === 1) return 0.34;
    if (hopsFromHead === 2) return 0.66;
    if (hopsFromHead === 3) return 0.86;
    return 1.0;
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
    g.appendChild(el('path', { d: 'M 2.5 -4.5 L -1.5 2', fill: 'none', 'stroke-width': 3.1 }));
    g.appendChild(el('path', { d: 'M -6.5 -2 L -1.5 -5 L 2 -4 L 7.5 -2.5', fill: 'none', 'stroke-width': 2.2 }));
    g.appendChild(el('path', { d: 'M -1.5 2 L 4.5 3.5 L 2.2 10', fill: 'none', 'stroke-width': 2.6 }));
    g.appendChild(el('path', { d: 'M -1.5 2 L -6.5 6.8 L -9.5 10.2', fill: 'none', 'stroke-width': 2.5 }));
    g.appendChild(el('line', { x1: -11, y1: -3.5, x2: -7.5, y2: -3.5, 'stroke-width': 1.35, opacity: 0.75 }));
    g.appendChild(el('line', { x1: -12, y1: 1.5, x2: -8.5, y2: 1.5, 'stroke-width': 1.35, opacity: 0.75 }));
    return g;
  }

  function buildTauntIcon(color, cx, cy, scale) {
    const g = el('g', { transform: `translate(${cx},${cy}) scale(${scale})` });
    g.appendChild(el('circle', { cx: 0, cy: 0, r: 14, fill: 'none', stroke: color, 'stroke-width': 2 }));
    g.appendChild(el('circle', { cx: -5.2, cy: -3.4, r: 3.4, fill: 'none', stroke: color, 'stroke-width': 1.8 }));
    g.appendChild(el('circle', { cx: -5.0, cy: -3.2, r: 1.3, fill: color }));
    g.appendChild(el('circle', { cx: 5.4, cy: -3.8, r: 4.0, fill: 'none', stroke: color, 'stroke-width': 1.8 }));
    g.appendChild(el('circle', { cx: 5.1, cy: -3.6, r: 1.4, fill: color }));
    g.appendChild(el('path', { d: 'M -6.2 3.2 Q 0 5.5 6.2 3.2', fill: 'none', stroke: color, 'stroke-width': 1.8, 'stroke-linecap': 'round' }));
    g.appendChild(el('path', { d: 'M -3.2 4.3 L -3.2 8.2 Q 0 11.4 3.2 8.2 L 3.2 4.3 Z', fill: color, stroke: color, 'stroke-width': 1.0, 'stroke-linejoin': 'round' }));
    g.appendChild(el('line', { x1: 0, y1: 4.5, x2: 0, y2: 8.4, stroke: '#151518', 'stroke-width': 1.2, 'stroke-linecap': 'round' }));
    return g;
  }

  function buildShieldIcon(color, cx, cy, scale, strokeColor) {
    const g = el('g', { transform: `translate(${cx},${cy}) scale(${scale})` });
    g.appendChild(el('path', {
      d: 'M 0 -13 L 10.5 -9.5 L 10.5 -0.8 C 10.5 6.2 5.4 10.8 0 13.4 C -5.4 10.8 -10.5 6.2 -10.5 -0.8 L -10.5 -9.5 Z',
      fill: color,
      stroke: strokeColor || color,
      'stroke-width': 1.2,
      'stroke-linejoin': 'round'
    }));
    return g;
  }

  class GgstControllerRenderer {
    constructor(container, options = {}) {
      this.container = container;
      this.config = Object.assign({
        panelOpacity: 0.44,
        scale: 1.0,
        trailDurationMs: 340,
        showStickTrail: true,
        showDashOnBall: true
      }, options);

      this.currentDir = 5;
      this.lastSequence = -1;
      this.hasInitializedState = false;
      this.activeButtons = new Set();
      this.buttonPressCounter = 0;

      // Trail state
      this.trailSegments = [];
      this.trailLinePool = [];
      this.trailOriginDot = null;

      // Snappy 18ms ball glide & motion-blur ghost state
      this.ballPrevPos = { x: GX, y: GY };
      this.ballTargetPos = { x: GX, y: GY };
      this.ballCurrentPos = { x: GX, y: GY };
      this.ballMoveStartAt = 0;
      this.ballGliding = false;

      // Unified 9-button ball-top follower state
      this.activeBallBadgeId = null;
      this.ballBadgePopStartAt = 0;
      this.ballBadgePopping = false;

      // Loop state
      this.rafId = null;
      this.lastFrameAt = 0;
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

      // Glossy 3D orange-red marble gradient
      const ballGrad = el('radialGradient', { id: `${uid}_ball`, cx: '35%', cy: '30%', r: '68%', fx: '30%', fy: '25%' });
      ballGrad.appendChild(el('stop', { offset: '0%',   'stop-color': '#FFFFFF' }));
      ballGrad.appendChild(el('stop', { offset: '16%',  'stop-color': '#FFAE78' }));
      ballGrad.appendChild(el('stop', { offset: '44%',  'stop-color': '#E63810' }));
      ballGrad.appendChild(el('stop', { offset: '80%',  'stop-color': '#A41904' }));
      ballGrad.appendChild(el('stop', { offset: '100%', 'stop-color': '#CE3A18' }));
      defs.appendChild(ballGrad);

      const btnGrad = el('radialGradient', { id: `${uid}_btn`, cx: '42%', cy: '30%', r: '72%' });
      btnGrad.appendChild(el('stop', { offset: '0%',   'stop-color': '#34343B' }));
      btnGrad.appendChild(el('stop', { offset: '72%',  'stop-color': '#1A1A1F' }));
      btnGrad.appendChild(el('stop', { offset: '100%', 'stop-color': '#0F0F12' }));
      defs.appendChild(btnGrad);

      const badgeDiscGrad = el('radialGradient', { id: `${uid}_badge_disc`, cx: '40%', cy: '30%', r: '72%' });
      badgeDiscGrad.appendChild(el('stop', { offset: '0%',   'stop-color': 'rgba(46,46,54,0.94)' }));
      badgeDiscGrad.appendChild(el('stop', { offset: '78%',  'stop-color': 'rgba(22,22,28,0.95)' }));
      badgeDiscGrad.appendChild(el('stop', { offset: '100%', 'stop-color': 'rgba(14,14,18,0.96)' }));
      defs.appendChild(badgeDiscGrad);

      const shadow = el('filter', { id: `${uid}_shadow`, x: '-25%', y: '-25%', width: '150%', height: '150%' });
      shadow.appendChild(el('feDropShadow', { dx: 0, dy: 1.8, stdDeviation: 1.6, 'flood-color': '#000000', 'flood-opacity': 0.48 }));
      defs.appendChild(shadow);

      // Pre-build ALL 9 button ball-top badge templates in <defs> (all ride directly inside ballGroup!)
      for (const def of BUTTON_DEFS) {
        const tpl = el('g', { id: `${uid}_badge_${def.id}` });
        tpl.appendChild(el('circle', {
          cx: 0, cy: 0, r: 22.0,
          fill: `url(#${uid}_badge_disc)`,
          stroke: 'rgba(16, 16, 20, 0.85)',
          'stroke-width': 3.4
        }));
        tpl.appendChild(el('circle', {
          cx: 0, cy: 0, r: 21.3,
          fill: 'none',
          stroke: '#E0E4EC',
          'stroke-width': 2.2
        }));
        const col = def.id === 'Dash' ? '#FFFFFF' : def.activeColor;
        if (def.type === 'text') {
          const multi = def.label.length > 1;
          const t = el('text', {
            x: 0,
            y: multi ? 7.8 : 9.6,
            'text-anchor': 'middle',
            'font-family': '"Segoe UI", "Arial Narrow", "Roboto", sans-serif',
            'font-weight': '500',
            'font-size': multi ? '21.5' : '27.5',
            'letter-spacing': multi ? '-0.6' : '0',
            fill: col
          });
          t.textContent = def.label;
          tpl.appendChild(t);
        } else if (def.type === 'dash') {
          tpl.appendChild(buildDashIcon('#FFFFFF', 0, 0, 1.12));
        } else if (def.type === 'taunt') {
          tpl.appendChild(buildTauntIcon(col, 0, 0, 0.96));
        } else if (def.type === 'shield') {
          tpl.appendChild(buildShieldIcon(col, 0, 0, 0.96, '#FFFFFF'));
        }
        defs.appendChild(tpl);
      }

      svg.appendChild(defs);

      // 1. Outer soft borderless translucent frosted light-grey rounded panel
      this.panelRect = el('rect', {
        x: 4, y: 4,
        width: LOGICAL_WIDTH - 8,
        height: LOGICAL_HEIGHT - 8,
        rx: 16, ry: 16,
        fill: `rgba(232, 232, 234, ${this.config.panelOpacity})`,
        stroke: 'none'
      });
      svg.appendChild(this.panelRect);

      // 2. Convex pillow-square 8-way restrictor gate
      const gatePathD = buildGatePath();
      svg.appendChild(el('path', {
        d: gatePathD,
        fill: 'rgba(126, 126, 130, 0.82)',
        stroke: '#CECED2',
        'stroke-width': 2.6,
        'stroke-linejoin': 'round'
      }));

      // 8 perimeter dots + subtle center dot (5)
      const gateDotsGroup = el('g', { class: 'gate-dots' });
      for (const d of [7, 8, 9, 4, 6, 1, 2, 3, 5]) {
        const pt = DIR_POS[d];
        gateDotsGroup.appendChild(el('circle', {
          cx: pt.x, cy: pt.y,
          r: d === 5 ? 4.3 : 4.8,
          fill: '#D2D2D6',
          stroke: 'rgba(90, 90, 98, 0.52)',
          'stroke-width': 0.85
        }));
      }
      svg.appendChild(gateDotsGroup);

      // 3. Pre-allocated SVG sub-chord line pool (zero linearGradient paint-server thrashing)
      this.trailGroup = el('g', { class: 'stick-trail-layer' });
      this.trailOriginDot = el('circle', { style: 'display:none;' });
      this.trailLinePool = [];
      const totalLines = MAX_TRAIL_SEGMENTS * SUB_CHORDS;
      for (let i = 0; i < totalLines; i++) {
        const lineNode = el('line', {
          'stroke-linecap': 'round',
          style: 'display:none;'
        });
        this.trailLinePool.push(lineNode);
        this.trailGroup.appendChild(lineNode);
      }
      this.trailGroup.appendChild(this.trailOriginDot);
      svg.appendChild(this.trailGroup);

      // 4. Glossy 3D orange-red marble ball-top (+ motion-blur ghost + unified 9-button follower badge!)
      this.ballGhostGroup = el('g', {
        transform: `translate(${GX}, ${GY})`,
        style: 'display:none;'
      });
      this.ballGhostGroup.appendChild(el('circle', {
        cx: 0, cy: 0, r: 21,
        fill: `url(#${uid}_ball)`,
        stroke: 'rgba(118, 22, 6, 0.85)',
        'stroke-width': 1.0
      }));
      svg.appendChild(this.ballGhostGroup);

      this.ballGroup = el('g', {
        transform: `translate(${GX}, ${GY})`,
        filter: `url(#${uid}_shadow)`
      });
      this.ballGroup.appendChild(el('circle', {
        cx: 0, cy: 0, r: 21,
        fill: `url(#${uid}_ball)`,
        stroke: 'rgba(118, 22, 6, 0.85)',
        'stroke-width': 1.2
      }));

      // Unified 9-button ball-top follower overlay: mounted INSIDE ballGroup so ALL buttons move 1:1 with the red ball!
      this.ballButtonOverlay = el('g', { style: 'display:none;', transform: 'scale(1)' });
      this.ballButtonUse = el('use');
      this.ballButtonOverlay.appendChild(this.ballButtonUse);
      this.ballGroup.appendChild(this.ballButtonOverlay);

      svg.appendChild(this.ballGroup);

      // 5. Right side: 9 GGST circular buttons with press-pop & release-squash bounce
      const btnLayer = el('g', { class: 'buttons-layer' });
      for (const def of BUTTON_DEFS) {
        const posGroup = el('g', {
          class: `ggst-btn ggst-btn-${def.id}`,
          'data-action': def.id,
          transform: `translate(${def.x}, ${def.y})`
        });
        const scaleGroup = el('g', { transform: 'scale(1)' });

        const baseCircle = el('circle', {
          cx: 0, cy: 0, r: 20.5,
          fill: `url(#${uid}_btn)`,
          filter: `url(#${uid}_shadow)`
        });
        scaleGroup.appendChild(baseCircle);

        const tintCircle = el('circle', {
          cx: 0, cy: 0, r: 19.6,
          fill: def.color,
          opacity: 0
        });
        scaleGroup.appendChild(tintCircle);

        const rimCircle = el('circle', {
          cx: 0, cy: 0, r: 20.5,
          fill: 'none',
          stroke: 'rgba(175, 180, 190, 0.53)',
          'stroke-width': 1.5
        });
        scaleGroup.appendChild(rimCircle);

        let glyphNode;
        if (def.type === 'text') {
          const multi = def.label.length > 1;
          glyphNode = el('text', {
            x: 0,
            y: multi ? 7.2 : 8.8,
            'text-anchor': 'middle',
            'font-family': '"Segoe UI", "Arial Narrow", "Roboto", sans-serif',
            'font-weight': '400',
            'font-size': multi ? '20.5' : '25.5',
            'letter-spacing': multi ? '-0.6' : '0',
            fill: def.color
          });
          glyphNode.textContent = def.label;
          scaleGroup.appendChild(glyphNode);
        } else if (def.type === 'dash') {
          glyphNode = buildDashIcon(def.color, 0, 0, 1.04);
          scaleGroup.appendChild(glyphNode);
        } else if (def.type === 'taunt') {
          glyphNode = buildTauntIcon(def.color, 0, 0, 0.94);
          scaleGroup.appendChild(glyphNode);
        } else if (def.type === 'shield') {
          glyphNode = buildShieldIcon(def.color, 0, 0, 0.94, def.color);
          scaleGroup.appendChild(glyphNode);
        }

        posGroup.appendChild(scaleGroup);
        btnLayer.appendChild(posGroup);
        this.buttonNodes.set(def.id, {
          def,
          scaleGroup,
          tintCircle,
          rimCircle,
          glyphNode,
          pressed: false,
          pressOrder: 0,
          currentScale: 1.0,
          animStartScale: 1.0,
          pressStartAt: 0,
          releaseStartAt: 0,
          animating: false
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

      const opacity = clamp(Number(this.config.panelOpacity ?? 0.44), 0, 1);
      const scale = clamp(Number(this.config.scale ?? 1.0), 0.5, 2.5);

      this.panelRect.setAttribute('fill', `rgba(232, 232, 234, ${opacity.toFixed(3)})`);
      this.wrapper.style.transform = `scale(${scale})`;
      this.wrapper.style.width = `${LOGICAL_WIDTH}px`;
      this.wrapper.style.height = `${LOGICAL_HEIGHT}px`;

      if (!this.config.showStickTrail) {
        this._hideAllTrailNodes();
      }
      this._updateBallButtonBadge(performance.now(), false);

      if (this._needsLoop()) {
        this._renderTrail(performance.now());
        this._ensureLoop();
      } else {
        this._stopLoop();
      }
    }

    updateInputState(state) {
      if (!state) return;
      if (typeof state.sequence === 'number') {
        if (state.sequence < this.lastSequence) return;
        this.lastSequence = state.sequence;
      }

      const now = performance.now();
      const isInitial = !this.hasInitializedState;
      this.hasInitializedState = true;

      const newDir = (state.direction >= 1 && state.direction <= 9) ? state.direction : 5;
      const targetPt = DIR_POS[newDir] || DIR_POS[5];

      if (isInitial) {
        this.currentDir = newDir;
        this.ballPrevPos = { x: targetPt.x, y: targetPt.y };
        this.ballTargetPos = { x: targetPt.x, y: targetPt.y };
        this.ballCurrentPos = { x: targetPt.x, y: targetPt.y };
        this.ballGliding = false;
        this.ballGroup.setAttribute('transform', `translate(${targetPt.x}, ${targetPt.y})`);
        this.ballGhostGroup.style.display = 'none';
      } else if (newDir !== this.currentDir) {
        const prevDir = this.currentDir;
        this.trailSegments.push({
          fromDir: prevDir,
          toDir: newDir,
          createdAt: now
        });
        if (this.trailSegments.length > MAX_TRAIL_SEGMENTS) {
          this.trailSegments.splice(0, this.trailSegments.length - MAX_TRAIL_SEGMENTS);
        }
        this.currentDir = newDir;

        const prevPt = DIR_POS[prevDir] || DIR_POS[5];
        this.ballPrevPos = { x: prevPt.x, y: prevPt.y };
        this.ballTargetPos = { x: targetPt.x, y: targetPt.y };
        this.ballMoveStartAt = now;
        this.ballGliding = true;
        this._updateBallGlide(now + 10);

        if (this.config.showStickTrail) {
          this._renderTrail(now);
        }
      }

      const activeSet = new Set(state.activeButtons || []);
      this.activeButtons = activeSet;
      let newlyPressedAny = false;

      for (const [id, entry] of this.buttonNodes.entries()) {
        const pressed = activeSet.has(id);
        const wasPressed = entry.pressed;
        if (wasPressed !== pressed) {
          if (pressed && !wasPressed) {
            entry.pressOrder = ++this.buttonPressCounter;
            newlyPressedAny = true;
          }
          entry.pressed = pressed;
          this._applyButtonVisual(entry, pressed, now, isInitial);
        }
      }

      this._updateBallButtonBadge(now, !isInitial && newlyPressedAny);

      // Do NOT overwrite this.lastFrameAt here so rapid sub-16ms inputs never starve _tick!
      if (this._needsLoop()) {
        this._ensureLoop();
      }
    }

    _updateBallButtonBadge(now, triggerPop) {
      if (!this.config.showDashOnBall) {
        this.ballButtonOverlay.style.display = 'none';
        this.ballButtonUse.removeAttribute('href');
        this.ballButtonUse.removeAttributeNS(XLINK_NS, 'href');
        this.activeBallBadgeId = null;
        this.ballBadgePopping = false;
        return;
      }

      let winner = null;
      for (const entry of this.buttonNodes.values()) {
        if (!entry.pressed) continue;
        if (!winner ||
            entry.pressOrder > winner.pressOrder ||
            (entry.pressOrder === winner.pressOrder && entry.def.prio > winner.def.prio)) {
          winner = entry;
        }
      }

      if (!winner) {
        this.ballButtonOverlay.style.display = 'none';
        this.ballButtonUse.removeAttribute('href');
        this.ballButtonUse.removeAttributeNS(XLINK_NS, 'href');
        this.activeBallBadgeId = null;
        this.ballBadgePopping = false;
        return;
      }

      const nextId = winner.def.id;
      const switched = this.activeBallBadgeId !== nextId;
      if (switched) {
        const href = `#${this.uid}_badge_${nextId}`;
        this.ballButtonUse.setAttribute('href', href);
        this.ballButtonUse.setAttributeNS(XLINK_NS, 'xlink:href', href);
        this.activeBallBadgeId = nextId;
      }

      this.ballButtonOverlay.style.display = 'inline';

      if (triggerPop && switched) {
        this.ballBadgePopStartAt = now;
        this.ballBadgePopping = true;
        this.ballButtonOverlay.setAttribute('transform', 'scale(1.090)');
      } else if (!this.ballBadgePopping) {
        this.ballButtonOverlay.setAttribute('transform', 'scale(1)');
      }
    }

    _updateBallBadgePop(now) {
      const t = clamp((now - this.ballBadgePopStartAt) / BALL_BADGE_POP_MS, 0, 1);
      if (t >= 1) {
        this.ballButtonOverlay.setAttribute('transform', 'scale(1)');
        this.ballBadgePopping = false;
        return;
      }
      const s = lerp(1.09, 1.0, t);
      this.ballButtonOverlay.setAttribute('transform', `scale(${s.toFixed(3)})`);
    }

    _applyButtonVisual(entry, pressed, now, isInitial) {
      const { def, tintCircle, rimCircle, glyphNode, scaleGroup } = entry;
      if (pressed) {
        const isDash = def.id === 'Dash';
        tintCircle.setAttribute('opacity', isDash ? '0.16' : '0.08');
        rimCircle.setAttribute('stroke', isDash ? 'rgba(240, 242, 248, 0.96)' : 'rgba(188, 194, 204, 0.86)');
        rimCircle.setAttribute('stroke-width', '1.9');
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
        rimCircle.setAttribute('stroke', 'rgba(175, 180, 190, 0.53)');
        rimCircle.setAttribute('stroke-width', '1.5');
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

      if (isInitial) {
        const s = pressed ? BTN_PRESSED_SCALE : 1.0;
        entry.currentScale = s;
        entry.animating = false;
        scaleGroup.setAttribute('transform', `scale(${s.toFixed(3)})`);
        return;
      }

      if (pressed) {
        entry.pressStartAt = now;
        entry.animStartScale = entry.currentScale;
        entry.animating = true;
        this._updateButtonScale(entry, now + 14);
      } else {
        entry.releaseStartAt = now;
        entry.currentScale = BTN_RELEASE_MIN_SCALE;
        entry.animating = true;
        scaleGroup.setAttribute('transform', `scale(${BTN_RELEASE_MIN_SCALE.toFixed(3)})`);
      }
    }

    _updateButtonScale(entry, now) {
      if (entry.pressed) {
        const t = clamp((now - entry.pressStartAt) / BTN_PRESS_POP_MS, 0, 1);
        const ease = 1 - (1 - t) * (1 - t);
        const s = lerp(entry.animStartScale, BTN_PRESSED_SCALE, ease);
        entry.currentScale = s;
        entry.scaleGroup.setAttribute('transform', `scale(${s.toFixed(3)})`);
        if (t >= 1) entry.animating = false;
      } else {
        const t = clamp((now - entry.releaseStartAt) / BTN_RELEASE_BOUNCE_MS, 0, 1);
        const ease = 1 - Math.pow(1 - t, 2.2);
        const s = lerp(BTN_RELEASE_MIN_SCALE, 1.0, ease);
        entry.currentScale = s;
        entry.scaleGroup.setAttribute('transform', `scale(${s.toFixed(3)})`);
        if (t >= 1) entry.animating = false;
      }
    }

    _updateBallGlide(now) {
      const t = clamp((now - this.ballMoveStartAt) / BALL_GLIDE_MS, 0, 1);
      if (t >= 1) {
        this.ballCurrentPos = { x: this.ballTargetPos.x, y: this.ballTargetPos.y };
        this.ballGliding = false;
        this.ballGroup.setAttribute('transform', `translate(${this.ballTargetPos.x}, ${this.ballTargetPos.y})`);
        this.ballGhostGroup.style.display = 'none';
        return;
      }

      const ease = 1 - (1 - t) * (1 - t);
      const cx = lerp(this.ballPrevPos.x, this.ballTargetPos.x, ease);
      const cy = lerp(this.ballPrevPos.y, this.ballTargetPos.y, ease);
      this.ballCurrentPos = { x: cx, y: cy };
      this.ballGroup.setAttribute('transform', `translate(${cx.toFixed(2)}, ${cy.toFixed(2)})`);

      const ghostEase = ease * 0.45;
      const gx = lerp(this.ballPrevPos.x, this.ballTargetPos.x, ghostEase);
      const gy = lerp(this.ballPrevPos.y, this.ballTargetPos.y, ghostEase);
      this.ballGhostGroup.setAttribute('transform', `translate(${gx.toFixed(2)}, ${gy.toFixed(2)})`);
      this.ballGhostGroup.setAttribute('opacity', ((1 - t) * 0.36).toFixed(3));
      this.ballGhostGroup.style.display = 'inline';
    }

    _hideAllTrailNodes() {
      this.trailOriginDot.style.display = 'none';
      for (let i = 0; i < this.trailLinePool.length; i++) {
        this.trailLinePool[i].style.display = 'none';
      }
    }

    _renderTrail(now) {
      const duration = Math.max(60, Number(this.config.trailDurationMs ?? 340));
      let n = 0;
      for (let i = 0; i < this.trailSegments.length; i++) {
        if ((now - this.trailSegments[i].createdAt) <= duration) {
          this.trailSegments[n++] = this.trailSegments[i];
        }
      }
      this.trailSegments.length = n;

      if (!this.config.showStickTrail || n === 0) {
        this._hideAllTrailNodes();
        return;
      }

      let poolIdx = 0;
      for (let i = 0; i < n; i++) {
        const seg = this.trailSegments[i];
        const timeAge = clamp((now - seg.createdAt) / duration, 0, 1);
        const hopsTo = (n - 1) - i;
        const hopsFrom = hopsTo + 1;

        const chainTailPressure = n > 5 ? clamp((hopsTo - 3) / 6.0, 0, 0.85) : 0;
        const age = Math.max(timeAge, chainTailPressure);

        const pFrom = DIR_POS[seg.fromDir] || DIR_POS[5];
        const pTo = (i === n - 1 && this.ballGliding)
          ? this.ballCurrentPos
          : (DIR_POS[seg.toDir] || DIR_POS[5]);

        const strokeWidth = age < 0.45
          ? lerp(12.8, 10.6, age / 0.45)
          : lerp(10.6, 2.8, (age - 0.45) / 0.55);
        const opacity = age < 0.68
          ? 1.0
          : lerp(1.0, 0.10, (age - 0.68) / 0.32);

        const widthStr = strokeWidth.toFixed(2);
        const opacityStr = opacity.toFixed(3);

        const colFrom = getNodeColorPosition(hopsFrom, n);
        const colTo = getNodeColorPosition(hopsTo, n);

        for (let sub = 0; sub < SUB_CHORDS; sub++) {
          const u0 = sub / SUB_CHORDS;
          const u1 = (sub + 1) / SUB_CHORDS;
          const uMid = (u0 + u1) * 0.5;
          const colPos = lerp(colFrom, colTo, uMid);
          const colIdx = clamp(Math.round(colPos * (COLOR_STEPS - 1)), 0, COLOR_STEPS - 1);

          const lineNode = this.trailLinePool[poolIdx++];
          lineNode.setAttribute('x1', lerp(pFrom.x, pTo.x, u0).toFixed(2));
          lineNode.setAttribute('y1', lerp(pFrom.y, pTo.y, u0).toFixed(2));
          lineNode.setAttribute('x2', lerp(pFrom.x, pTo.x, u1).toFixed(2));
          lineNode.setAttribute('y2', lerp(pFrom.y, pTo.y, u1).toFixed(2));
          lineNode.setAttribute('stroke', SPECTRUM_CSS[colIdx]);
          lineNode.setAttribute('stroke-width', widthStr);
          lineNode.setAttribute('opacity', opacityStr);
          lineNode.style.display = 'inline';
        }

        if (i === 0) {
          const tailColIdx = clamp(Math.round(colFrom * (COLOR_STEPS - 1)), 0, COLOR_STEPS - 1);
          const dotR = Math.max(strokeWidth * 0.56, age < 0.70 ? 5.0 : strokeWidth * 0.52);
          this.trailOriginDot.setAttribute('cx', pFrom.x);
          this.trailOriginDot.setAttribute('cy', pFrom.y);
          this.trailOriginDot.setAttribute('r', dotR.toFixed(2));
          this.trailOriginDot.setAttribute('fill', SPECTRUM_CSS[tailColIdx]);
          this.trailOriginDot.setAttribute('opacity', opacityStr);
          this.trailOriginDot.style.display = 'inline';
        }
      }

      for (let i = poolIdx; i < this.trailLinePool.length; i++) {
        this.trailLinePool[i].style.display = 'none';
      }
    }

    _needsLoop() {
      if (this.ballGliding) return true;
      if (this.ballBadgePopping) return true;
      if (this.config.showStickTrail && this.trailSegments.length > 0) return true;
      for (const entry of this.buttonNodes.values()) {
        if (entry.animating) return true;
      }
      return false;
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
      if (this.destroyed) return;

      if (this.lastFrameAt <= 0 || now < this.lastFrameAt || (now - this.lastFrameAt) >= MIN_FRAME_MS) {
        this.lastFrameAt = now;

        if (this.ballGliding) {
          this._updateBallGlide(now);
        }
        if (this.ballBadgePopping) {
          this._updateBallBadgePop(now);
        }
        if (this.config.showStickTrail && (this.trailSegments.length > 0 || this.ballGliding)) {
          this._renderTrail(now);
        }
        for (const entry of this.buttonNodes.values()) {
          if (entry.animating) {
            this._updateButtonScale(entry, now);
          }
        }
      }

      if (this._needsLoop()) {
        this.rafId = requestAnimationFrame(this._tickBound);
      } else {
        this.lastFrameAt = 0;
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
