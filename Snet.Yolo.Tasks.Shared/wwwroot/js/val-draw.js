// 验证页：原图上绘制识别结果（兼容 Snet.Yolo.Server 返回的结构与五种任务类型的绘制）
//  - ObjectDetection: 矩形框 + 标签
//  - Segmentation   : 掩码(bit-packed) + 框 + 标签（掩码格式不符时回退半透明框）
//  - ObbDetection   : 旋转矩形（OrientationAngle）+ 标签
//  - PoseEstimation : 框 + 关键点（圆点 + 序号）
//  - Classification : 无框，顶部横幅显示 标签 + 置信度
function num(v, dflt) { const n = Number(v); return Number.isFinite(n) ? n : dflt; }
function pick(o, keys, dflt) { for (const k of keys) { if (o != null && o[k] != null) return o[k]; } return dflt; }
function bboxOf(b) {
  if (typeof b.x === "number" && b.width != null) return { x: b.x, y: b.y, w: b.width, h: b.height };
  if (typeof b.Y !== "undefined" && typeof b.X !== "undefined" && typeof b.Width !== "undefined") return { x: b.X, y: b.Y, w: b.Width, h: b.Height };
  if (typeof b.Position === "string") {
    const m = b.Position.match(/Left=([-.\d]+),Top=([-.\d]+),Width=([-.\d]+),Height=([-.\d]+)/);
    if (m) return { x: +m[1], y: +m[2], w: +m[3], h: +m[4] };
    if (typeof b.BoundingBox === "string") {
      const mm = b.BoundingBox.match(/Left=([-.\d]+),Top=([-.\d]+),Width=([-.\d]+),Height=([-.\d]+)/);
      if (mm) return { x: +mm[1], y: +mm[2], w: +mm[3], h: +mm[4] };
    }
  }
  if (typeof b.BoundingBox === "object" && b.BoundingBox) {
    const bb = b.BoundingBox, attrs = ["X", "Left", "XCoordinate"];
    return { x: num(pick(bb, ["X", "Left", "XCoordinate"]), NaN), y: num(pick(bb, ["Y", "Top"]), NaN), w: num(pick(bb, ["Width", "W"]), NaN), h: num(pick(bb, ["Height", "H"]), NaN) };
  }
  return null;
}
function coordOf(kp) {
  const co = kp.Coordinates || kp.coordinates || kp;
  return { x: num(pick(co, ["X", "x", "Left"], NaN), NaN), y: num(pick(co, ["Y", "y", "Top"], NaN), NaN) };
}
function labelOf(b) {
  const lab = pick(b, ["Label", "label", "Info", "InfoText"], null);
  if (lab != null) { return typeof lab === "string" ? lab : (lab.Name ?? lab.name ?? "?"); }
  return "?";
}
function drawRotated(ctx, cx, cy, w, h, deg) {
  ctx.save(); ctx.translate(cx, cy); ctx.rotate(deg * Math.PI / 180);
  ctx.strokeRect(-w / 2, -h / 2, w, h); ctx.restore();
}
const boxStyle = { lineWidth: 3, fontSize: 15, fontFamily: "system-ui, sans-serif", labelHeight: 22 };

/** 以实际载入的图像像素为单位计算边框与左上角的标签，随图片等比缩放。 */
function boxLabelLayout(context, box, text, imageWidth) {
  context.font = `${boxStyle.fontSize}px ${boxStyle.fontFamily}`;
  const width = context.measureText(text).width + 12;
  const x = Math.max(0, Math.min(box.x, imageWidth - width));
  return {
    x, y: Math.max(0, box.y - boxStyle.labelHeight), width, height: boxStyle.labelHeight,
    textX: x + 5, textY: Math.max(boxStyle.fontSize, box.y - 6)
  };
}

/** 绘制 YOLO 图片或视频的一条检测结果；支持 OBB 旋转角。 */
function paintDetectionBox(context, box, text, angle = null) {
  context.lineWidth = boxStyle.lineWidth;
  context.strokeStyle = "#ff3b30";
  if (angle === null) { context.strokeRect(box.x, box.y, box.w, box.h); }
  else { drawRotated(context, box.x + box.w / 2, box.y + box.h / 2, box.w, box.h, angle); }
  const label = boxLabelLayout(context, box, text, context.canvas.width);
  context.fillStyle = "#ff3b30";
  context.fillRect(label.x, label.y, label.width, label.height);
  context.fillStyle = "#fff";
  context.fillText(text, label.textX, label.textY);
}

const boxOverlays = new Map();

/** 使用同一套框线和文字尺寸绘制 SVG 标注，原图保持独立且放大后文字仍清晰。 */
export function drawBoxOverlay(svgId, boxes, referenceWidth, referenceHeight) {
  detachBoxOverlay(svgId);
  const svg = document.getElementById(svgId);
  const image = svg?.previousElementSibling;
  if (!(image instanceof HTMLImageElement) || referenceWidth <= 0 || referenceHeight <= 0) { return; }
  const context = document.createElement("canvas").getContext("2d");
  const element = (tag, attributes) => {
    const node = document.createElementNS("http://www.w3.org/2000/svg", tag);
    for (const [name, value] of Object.entries(attributes)) { node.setAttribute(name, value); }
    return node;
  };
  const render = () => {
    const width = image.naturalWidth, height = image.naturalHeight;
    if (!width || !height) { return; }
    const sx = width / referenceWidth, sy = height / referenceHeight;
    const fragment = document.createDocumentFragment();
    for (const { bounds, label, color, dashed } of boxes) {
      const box = { x: bounds.x * sx, y: bounds.y * sy, w: bounds.width * sx, h: bounds.height * sy };
      const tag = boxLabelLayout(context, box, label, width);
      const group = element("g", {});
      const outline = element("rect", {
        x: box.x, y: box.y, width: box.w, height: box.h, fill: "none",
        stroke: color, "stroke-width": boxStyle.lineWidth
      });
      if (dashed) { outline.setAttribute("stroke-dasharray", "10 5"); }
      const background = element("rect", { x: tag.x, y: tag.y, width: tag.width, height: tag.height, fill: color });
      const text = element("text", {
        x: tag.textX, y: tag.textY, fill: color === "#fff" ? "#141414" : "#fff",
        "font-size": boxStyle.fontSize, "font-family": boxStyle.fontFamily
      });
      text.textContent = label;
      group.append(outline, background, text);
      fragment.append(group);
    }
    svg.setAttribute("viewBox", `0 0 ${width} ${height}`);
    svg.replaceChildren(fragment);
  };
  image.addEventListener("load", render);
  boxOverlays.set(svgId, () => image.removeEventListener("load", render));
  render();
}

/** 移除图片加载回调，避免关闭弹窗后继续绘制。 */
export function detachBoxOverlay(svgId) {
  boxOverlays.get(svgId)?.();
  boxOverlays.delete(svgId);
}
// Server 掩码为连续像素、LSB first，无行尾补齐；先按原始框解码，再缩放。
function drawMask(ctx, maskBytes, bb, sx, sy) {
  const bw = Math.round(bb.w), bh = Math.round(bb.h);
  if (!maskBytes || !bw || !bh) return false;
  try {
    if (typeof maskBytes === "string") { maskBytes = Uint8Array.from(atob(maskBytes), c => c.charCodeAt(0)); }
    if (maskBytes.length < Math.ceil(bw * bh / 8)) return false;
    const overlay = document.createElement("canvas"); overlay.width = bw; overlay.height = bh;
    const overlayCtx = overlay.getContext("2d");
    const img = overlayCtx.createImageData(bw, bh);
    const d = img.data;
    for (let yy = 0; yy < bh; yy++) {
      for (let xx = 0; xx < bw; xx++) {
        const index = yy * bw + xx;
        const byte = maskBytes[index >> 3];
        if (byte & (1 << (index & 7))) {
          const i4 = (yy * bw + xx) * 4;
          d[i4] = 255; d[i4 + 1] = 45; d[i4 + 2] = 85; d[i4 + 3] = 120;
        }
      }
    }
    overlayCtx.putImageData(img, 0, 0);
    ctx.drawImage(overlay, bb.x * sx, bb.y * sy, bb.w * sx, bb.h * sy);
    return true;
  } catch { return false; }
}

export async function draw(canvasId, imageUrl, resultJson, type, showAnnotations = true, referenceWidth = 0, referenceHeight = 0, fallbackImageUrl = "") {
  const c = document.getElementById(canvasId);
  if (!c) { return; }
  const wrap = c.parentElement;
  wrap?.classList.remove("drawn");
  const ctx = c.getContext("2d");
  ctx.clearRect(0, 0, c.width, c.height);
  let boxes = [];
  // showAnnotations=false 时只画原图（大图查看器的"原图"勾选）
  if (showAnnotations !== false) {
    try { const r = JSON.parse(resultJson); boxes = r.ResultData || r.resultData || []; } catch { return; }
  }
  const t = String(type || "ObjectDetection").toLowerCase();
  const img = new Image();
  // 必须由"绘制完成"来 resolve，而不是监听 load 事件：属性 onload 处理器排在
  // addEventListener 之后执行，先 resolve 会让 await draw(...) 在画布还没画好时就返回
  // （调用方以为已就绪，实际看到的还是空白画布）。
  let resolvePainted;
  let paintedOk = false;
  const painted = new Promise((resolve) => { resolvePainted = resolve; });
  img.onload = () => {
    c.width = img.naturalWidth; c.height = img.naturalHeight;
    ctx.drawImage(img, 0, 0);
    // 识别框坐标是"原图像素"空间；画布现在放的是预览图（更小），必须按比例缩放，
    // 否则框会画到画布外面（表现为"识别有结果但看不到任何框"）。
    let sx = referenceWidth > 0 ? c.width / referenceWidth : 1;
    let sy = referenceHeight > 0 ? c.height / referenceHeight : 1;
    // 兜底：拿不到参考尺寸时，只要框的范围超出画布就整体缩进画布（只缩不放），
    // 保证"识别有结果"时一定看得见框，而不是画到画布外面。
    if (referenceWidth <= 0 || referenceHeight <= 0) {
      let maxX = 0, maxY = 0;
      for (const b of boxes) {
        const bb = bboxOf(b);
        if (!bb) { continue; }
        maxX = Math.max(maxX, bb.x + bb.w);
        maxY = Math.max(maxY, bb.y + bb.h);
      }
      if (maxX > c.width || maxY > c.height) {
        const fit = Math.min(c.width / Math.max(1, maxX), c.height / Math.max(1, maxY));
        sx = sy = fit * 0.98;   // 留一点边距，避免线宽被裁掉
      }
    }
    for (const b of boxes) {
      const bb = bboxOf(b);
      const base = labelOf(b);
      const conf = b.Confidence != null ? " " + Math.round(num(b.Confidence, 0) * 100) + "%" : "";
      const txt = String(base) + conf;
      // 分类：无框 → 顶部横幅
      if (t.includes("class")) {
        ctx.font = "600 18px system-ui, sans-serif";
        const w2 = ctx.measureText(txt).width + 28;
        const x0 = Math.max(4, c.width / 2 - w2 / 2);
        ctx.fillStyle = "rgba(0,0,0,.62)";
        ctx.beginPath(); ctx.roundRect(x0, 8, w2, 34, 8); ctx.fill();
        ctx.fillStyle = "#fff"; ctx.fillText(txt, x0 + 14, 31);
        continue;
      }
      if (!bb) { continue; }
      const originalBox = { ...bb };
      if (sx !== 1 || sy !== 1) { bb.x *= sx; bb.y *= sy; bb.w *= sx; bb.h *= sy; }
      // 分割：先掩码，再框
      if (t.includes("segment")) {
        const mask = pick(b, ["BitPackedPixelMask", "bitPackedPixelMask"], null);
        if (!drawMask(ctx, mask, originalBox, sx, sy)) {
          ctx.fillStyle = "rgba(255,59,48,.18)"; ctx.fillRect(bb.x, bb.y, bb.w, bb.h);
        }
      }
      // OBB：旋转框（默认正框也可用）
      const angle = t.includes("obb") && b.OrientationAngle != null ? num(b.OrientationAngle, 0) : null;
      paintDetectionBox(ctx, bb, txt, angle);
      // 姿态：关键点
      if (t.includes("pose") && Array.isArray(b.KeyPoints)) {
        let pi = 0;
        for (const kp of b.KeyPoints) {
          const co = coordOf(kp);
          const kx = co.x, ky = co.y;
          const px = Number.isFinite(kx) ? (kx < 2 ? kx * c.width : kx * sx) : NaN;
          const py = Number.isFinite(ky) ? (ky < 2 ? ky * c.height : ky * sy) : NaN;
          if (Number.isFinite(px) && Number.isFinite(py) && px >= 0 && py >= 0) {
            ctx.beginPath(); ctx.arc(px, py, 5, 0, Math.PI * 2);
            ctx.fillStyle = "#22c55e"; ctx.fill();
            ctx.strokeStyle = "#fff"; ctx.lineWidth = 1.5; ctx.stroke();
            ctx.fillStyle = "#fff"; ctx.font = "11px system-ui, sans-serif";
            ctx.fillText(String(++pi), px + 7, py - 5);
          }
        }
      }
    }
    wrap?.classList.add("drawn");
    paintedOk = true;
    resolvePainted();
  };
  // 预览图取不到时退回原图（与 <img> 的兜底一致），避免"图片能看、框却不画"
  img.onerror = () => {
    if (fallbackImageUrl && fallbackImageUrl !== imageUrl && img.src.indexOf(fallbackImageUrl) < 0) {
      img.src = fallbackImageUrl;
      return;
    }
    resolvePainted();
  };
  img.src = imageUrl;
  await painted;
  return paintedOk;   // 调用方据此区分"画好了"与"图没加载出来"
}

const videoOverlays = new Map();

/** Displays time-synchronized detection boxes over a playable video. */
export function showVideoAnnotations(videoId, canvasId, frameResults, type) {
  const video = document.getElementById(videoId);
  const canvas = document.getElementById(canvasId);
  if (!(video instanceof HTMLVideoElement) || !(canvas instanceof HTMLCanvasElement)) { return; }
  videoOverlays.get(canvasId)?.dispose();

  const frames = (frameResults || []).map(frame => {
    let result = {};
    try { result = JSON.parse(frame.resultJson ?? frame.ResultJson ?? "{}"); } catch { }
    return {
      time: Number(frame.timeSeconds ?? frame.TimeSeconds ?? 0),
      boxes: result.ResultData || result.resultData || [],
    };
  }).sort((left, right) => left.time - right.time);
  const context = canvas.getContext("2d");
  let animationFrame = 0;

  const resize = () => {
    if (!video.videoWidth || !video.videoHeight) { return; }
    canvas.width = video.videoWidth;
    canvas.height = video.videoHeight;
    const videoRect = video.getBoundingClientRect();
    const parentRect = canvas.parentElement.getBoundingClientRect();
    canvas.style.left = `${videoRect.left - parentRect.left}px`;
    canvas.style.top = `${videoRect.top - parentRect.top}px`;
    canvas.style.width = `${videoRect.width}px`;
    canvas.style.height = `${videoRect.height}px`;
  };

  const render = () => {
    resize();
    context.clearRect(0, 0, canvas.width, canvas.height);
    if (frames.length > 0) {
      let nearest = frames[0];
      for (const frame of frames) {
        if (Math.abs(frame.time - video.currentTime) <= Math.abs(nearest.time - video.currentTime)) { nearest = frame; }
      }
      for (const detection of nearest.boxes) {
        const box = bboxOf(detection);
        if (!box) { continue; }
        const confidence = detection.Confidence ?? detection.confidence;
        const text = `${labelOf(detection)}${confidence == null ? "" : ` ${Math.round(Number(confidence) * 100)}%`}`;
        paintDetectionBox(context, box, text);
      }
    }
    if (!video.paused && !video.ended) { animationFrame = requestAnimationFrame(render); }
  };
  const onPlay = () => { cancelAnimationFrame(animationFrame); render(); };
  const onTimeChange = () => render();
  const resizeObserver = new ResizeObserver(resize);
  resizeObserver.observe(video);
  video.addEventListener("play", onPlay);
  video.addEventListener("seeked", onTimeChange);
  video.addEventListener("timeupdate", onTimeChange);
  video.addEventListener("loadedmetadata", onTimeChange);
  const dispose = () => {
    cancelAnimationFrame(animationFrame);
    resizeObserver.disconnect();
    video.removeEventListener("play", onPlay);
    video.removeEventListener("seeked", onTimeChange);
    video.removeEventListener("timeupdate", onTimeChange);
    video.removeEventListener("loadedmetadata", onTimeChange);
  };
  videoOverlays.set(canvasId, { dispose });
  render();
}

/** Keeps the validation log viewport pinned to the newest entry. */
export function scrollToBottom(elementId) {
  const element = document.getElementById(elementId);
  if (element) { element.scrollTop = element.scrollHeight; }
}

/* ------------------------------------------------------------------------- *
 * 验证页大图查看器（只用于图片，视频不走这里）：
 *   滚轮 = 以光标为中心缩放；按住拖动 = 平移；双击图片或"还原"按钮 = 恢复初始大小；
 *   Esc 或关闭按钮 = 关闭。
 * 缩放/平移用 CSS transform 实现（origin: 0 0），原图和画布保留原始分辨率。
 * ------------------------------------------------------------------------- */
const imageViewers = new Map();
const MIN_VIEWER_SCALE = 0.2;
const MAX_VIEWER_SCALE = 20;
/** 查看器"代次"：关闭时是后台异步卸载的，代次用于忽略迟到的卸载请求，避免拆掉刚重开的查看器。 */
let viewerGeneration = 0;

/**
 * 给弹窗里的画布装上缩放/拖动交互。
 * @param {string} stageId 视口容器（overflow:hidden、relative）
 * @param {string} canvasId 显示图片/标注的画布
 * @param {string} closeButtonId 关闭按钮 id（Esc 触发它的 click）
 * @returns {number} 本次安装的代次，卸载时原样传回 detachImageViewer
 */
export function attachImageViewer(stageId, canvasId, closeButtonId) {
  detachImageViewer();
  const stage = document.getElementById(stageId);
  const canvas = document.getElementById(canvasId);
  if (!stage || !canvas) { return 0; }

  const state = { scale: 1, x: 0, y: 0, dragging: false, pointerId: -1, lastX: 0, lastY: 0, moved: false };

  const apply = () => {
    canvas.style.transformOrigin = "0 0";
    canvas.style.transform = `translate(${state.x}px, ${state.y}px) scale(${state.scale})`;
    canvas.style.cursor = state.dragging ? "grabbing" : "grab";
  };

  const reset = () => {
    state.scale = 1; state.x = 0; state.y = 0;
    apply();
  };

  // 以光标（clientX/clientY）为锚点缩放：光标下的像素在缩放前后保持不动
  const zoomAt = (clientX, clientY, factor) => {
    const next = Math.min(MAX_VIEWER_SCALE, Math.max(MIN_VIEWER_SCALE, state.scale * factor));
    if (next === state.scale) { return; }
    const rect = stage.getBoundingClientRect();
    const cx = clientX - rect.left;
    const cy = clientY - rect.top;
    const k = next / state.scale;
    const left = canvas.offsetLeft;
    const top = canvas.offsetTop;
    state.x = cx - left - (cx - left - state.x) * k;
    state.y = cy - top - (cy - top - state.y) * k;
    state.scale = next;
    apply();
  };

  const onWheel = (event) => {
    event.preventDefault();
    let delta = event.deltaY;
    if (event.deltaMode === 1) { delta *= 16; }      // 行
    else if (event.deltaMode === 2) { delta *= 100; } // 页
    zoomAt(event.clientX, event.clientY, Math.exp(-delta * 0.0015));
  };

  const onPointerDown = (event) => {
    if (event.button !== 0 && event.pointerType === "mouse") { return; }
    if (event.target instanceof Element && event.target.closest(".ls-viewer-tools, .ls-viewer-nav")) { return; }
    state.dragging = true;
    state.moved = false;
    state.pointerId = event.pointerId;
    state.lastX = event.clientX;
    state.lastY = event.clientY;
    try { stage.setPointerCapture(event.pointerId); } catch { }
    apply();
  };

  const onPointerMove = (event) => {
    if (!state.dragging || event.pointerId !== state.pointerId) { return; }
    const dx = event.clientX - state.lastX;
    const dy = event.clientY - state.lastY;
    if (dx !== 0 || dy !== 0) { state.moved = true; }
    state.lastX = event.clientX;
    state.lastY = event.clientY;
    state.x += dx;
    state.y += dy;
    apply();
  };

  const onPointerUp = (event) => {
    if (event.pointerId !== state.pointerId) { return; }
    state.dragging = false;
    state.pointerId = -1;
    try { stage.releasePointerCapture(event.pointerId); } catch { }
    apply();
    // 点背景关闭：在这里判断最可靠（click 事件的 target 会被 pointer capture 改写）。
    // 没有拖动过、且按下的位置落在图片矩形之外 → 视为点击背景。
    if (state.moved) { state.moved = false; return; }
    const rect = canvas.getBoundingClientRect();
    const inside = event.clientX >= rect.left && event.clientX <= rect.right
      && event.clientY >= rect.top && event.clientY <= rect.bottom;
    if (inside) { return; }
    const close = document.getElementById(closeButtonId);
    if (close) { close.click(); }
  };

  // 双击画布/视口还原（拖动结束后的 dblclick 不还原，避免误触）
  const onDoubleClick = () => { if (!state.moved) { reset(); } };

  const onKeyDown = (event) => {
    if (event.key !== "Escape") { return; }
    const close = document.getElementById(closeButtonId);
    if (!close) { dispose(); return; }   // 弹窗已消失：自行卸掉 Esc 监听
    close.click();
  };

  // 点击"背景"关闭：只认落在 stage 自身的点击（图片、工具条、提示条都不算），且拖动结束的那次不算。
  // 走关闭按钮的 click（与 Esc 同一条路径），不依赖 Blazor 的事件委托。

  stage.addEventListener("wheel", onWheel, { passive: false });
  stage.addEventListener("pointerdown", onPointerDown);
  stage.addEventListener("pointermove", onPointerMove);
  stage.addEventListener("pointerup", onPointerUp);
  stage.addEventListener("pointercancel", onPointerUp);
  stage.addEventListener("dblclick", onDoubleClick);
  const onDragStart = event => event.preventDefault();
  stage.addEventListener("dragstart", onDragStart);
  document.addEventListener("keydown", onKeyDown);

  let disposed = false;
  function dispose() {
    if (disposed) { return; }
    disposed = true;
    stage.removeEventListener("wheel", onWheel);
    stage.removeEventListener("pointerdown", onPointerDown);
    stage.removeEventListener("pointermove", onPointerMove);
    stage.removeEventListener("pointerup", onPointerUp);
    stage.removeEventListener("pointercancel", onPointerUp);
    stage.removeEventListener("dblclick", onDoubleClick);
    stage.removeEventListener("dragstart", onDragStart);
    document.removeEventListener("keydown", onKeyDown);
    // 只在仍是当前这一代时移除登记（否则会把后来新装的查看器从表里删掉）
    if (imageViewers.get(stageId)?.dispose === dispose) { imageViewers.delete(stageId); }
  }

  const generation = ++viewerGeneration;
  imageViewers.set(stageId, { generation, reset, dispose });
  reset();
  return generation;
}

/** 还原到初始大小（"还原"按钮）。 */
export function resetImageViewer(stageId) {
  imageViewers.get(stageId)?.reset();
}

/**
 * 关闭弹窗时卸载交互与 Esc 监听。
 * @param {string} [stageId] 省略表示全部卸载
 * @param {number} [generation] attachImageViewer 返回的代次；传入时若已被新查看器顶替则忽略本次卸载
 */
export function detachImageViewer(stageId, generation) {
  if (stageId) {
    const viewer = imageViewers.get(stageId);
    if (!viewer) { return; }
    if (generation != null && viewer.generation !== generation) { return; }
    viewer.dispose();
    return;
  }
  for (const viewer of [...imageViewers.values()]) { viewer.dispose(); }
}
