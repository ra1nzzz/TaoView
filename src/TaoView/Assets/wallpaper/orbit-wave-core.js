(function (root, factory) {
  const api = factory();
  if (typeof module === 'object' && module.exports) {
    module.exports = api;
  }
  if (root) {
    root.TaoOrbitWaveCore = api;
  }
})(typeof window !== 'undefined' ? window : globalThis, function () {
  'use strict';

  const INTRO_DURATION_SEC = 4.5;
  const EXIT_DURATION_SEC = 1.0;
  const EXP_NEG_10 = Math.exp(-10.0);
  const EXP_DENOM = 1.0 - EXP_NEG_10;

  // Tokyo-Night fallbacks when any theme token channel is missing or invalid
  const TOKYO_NIGHT_FALLBACK = Object.freeze({
    primary: [0x7A / 255, 0xA2 / 255, 0xF7 / 255],
    secondary: [0xBB / 255, 0x9A / 255, 0xF7 / 255],
    surface: [0x24 / 255, 0x28 / 255, 0x3B / 255],
    error: [0xF7 / 255, 0x76 / 255, 0x8E / 255]
  });

  // Fullscreen single oversized triangle (-1,-1 -> 3,-1 -> -1,3) avoids diagonal overdraw
  const FULLSCREEN_TRIANGLE_VERTICES = new Float32Array([-1, -1, 3, -1, -1, 3]);

  function clamp01(v) {
    return v < 0 ? 0 : (v > 1 ? 1 : v);
  }

  function sanitizeVec3(vec, fallback) {
    if (!Array.isArray(vec) || vec.length < 3) {
      return [fallback[0], fallback[1], fallback[2]];
    }
    const r = Number(vec[0]);
    const g = Number(vec[1]);
    const b = Number(vec[2]);
    if (!Number.isFinite(r) || !Number.isFinite(g) || !Number.isFinite(b)) {
      return [fallback[0], fallback[1], fallback[2]];
    }
    return [clamp01(r), clamp01(g), clamp01(b)];
  }

  /**
   * Frame-rate-independent exponential color interpolation:
   * alpha = 1.0 - pow(1.0 - 0.025, dt * 60.0)
   */
  function computeColorLerpAlpha(dt) {
    const safeDt = Math.max(0, Number(dt) || 0);
    if (safeDt === 0) return 0;
    return 1.0 - Math.pow(1.0 - 0.025, safeDt * 60.0);
  }

  function stepColorVec3(current, target, dt) {
    const alpha = computeColorLerpAlpha(dt);
    current[0] += (target[0] - current[0]) * alpha;
    current[1] += (target[1] - current[1]) * alpha;
    current[2] += (target[2] - current[2]) * alpha;
    return current;
  }

  /**
   * Evaluates lifecycle envelope state for intro (4.5s), exit (1.0s), normal, and hidden.
   */
  function evaluateLifecycleEnvelope(mode, elapsedSec) {
    const tSec = Math.max(0, Number(elapsedSec) || 0);

    if (mode === 'intro') {
      const p = tSec / INTRO_DURATION_SEC;
      if (p >= 1.0) {
        return {
          mode: 'normal',
          visibility: 1.0,
          brightnessCoeff: 1.0,
          envelopeSpeed: 1.0,
          done: true
        };
      }

      const visibility = p < 0.22 ? (p / 0.22) : 1.0;
      const brightnessCoeff = visibility;
      let envelopeSpeed;
      if (p < 0.05) {
        const t = p / 0.05;
        const eased = t * t * (3.0 - 2.0 * t);
        envelopeSpeed = 0.01 + (34.0 - 0.01) * eased;
      } else if (p < 0.08) {
        envelopeSpeed = 34.0;
      } else {
        const t = (p - 0.08) / 0.92;
        envelopeSpeed = 1.0 + 33.0 * (Math.exp(-10.0 * t) - EXP_NEG_10) / EXP_DENOM;
      }

      return {
        mode: 'intro',
        visibility,
        brightnessCoeff,
        envelopeSpeed,
        done: false
      };
    }

    if (mode === 'exit') {
      const p = tSec / EXIT_DURATION_SEC;
      if (p >= 1.0) {
        return {
          mode: 'hidden',
          visibility: 0.0,
          brightnessCoeff: 0.0,
          envelopeSpeed: 0.15,
          done: true
        };
      }

      const visibility = 1.0 - p;
      const brightnessCoeff = visibility;
      const eased = p * p * (3.0 - 2.0 * p);
      const envelopeSpeed = 1.0 - 0.85 * eased;

      return {
        mode: 'exit',
        visibility,
        brightnessCoeff,
        envelopeSpeed,
        done: false
      };
    }

    if (mode === 'hidden') {
      return {
        mode: 'hidden',
        visibility: 0.0,
        brightnessCoeff: 0.0,
        envelopeSpeed: 0.0,
        done: true
      };
    }

    return {
      mode: 'normal',
      visibility: 1.0,
      brightnessCoeff: 1.0,
      envelopeSpeed: 1.0,
      done: false
    };
  }

  /**
   * Accumulates continuous phase time without jumps when speed changes.
   */
  function integrateMotionTime(motionTime, dt, envelopeSpeed, userShaderSpeed) {
    const safeDt = Math.max(0, Number(dt) || 0);
    const envSpd = Math.max(0, Number(envelopeSpeed) || 0);
    const usrSpd = Math.max(0, Number(userShaderSpeed) || 0);
    return (Number(motionTime) || 0) + safeDt * envSpd * usrSpd;
  }

  function computeRenderDimensions(innerW, innerH, rawDpr, renderScale, maxDim) {
    const capDim = Number.isFinite(maxDim) && maxDim > 0 ? maxDim : 4096;
    const dpr = Math.min(Math.max(1.0, Number(rawDpr) || 1.0), 2.0);
    const scale = Math.max(0.5, Math.min(1.0, Number(renderScale) || 1.0));
    const width = Math.max(2, Math.min(capDim, Math.floor((Number(innerW) || 2) * dpr * scale)));
    const height = Math.max(2, Math.min(capDim, Math.floor((Number(innerH) || 2) * dpr * scale)));
    return { width, height, dpr, scale };
  }

  return {
    INTRO_DURATION_SEC,
    EXIT_DURATION_SEC,
    TOKYO_NIGHT_FALLBACK,
    FULLSCREEN_TRIANGLE_VERTICES,
    sanitizeVec3,
    computeColorLerpAlpha,
    stepColorVec3,
    evaluateLifecycleEnvelope,
    integrateMotionTime,
    computeRenderDimensions
  };
});
