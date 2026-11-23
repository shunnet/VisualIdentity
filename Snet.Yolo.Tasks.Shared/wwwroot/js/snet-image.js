// 图片加载兜底：预览图取不到时自动退回原图，绝不在页面上留下破图图标。
// 用法：<img src="<预览地址>" data-original="<原图地址>" onerror="snetImageFallback(this)" />
(function () {
  window.snetImageFallback = function (img) {
    try {
      if (!img || img.dataset.snetFallbackDone === "1") { return; }
      img.dataset.snetFallbackDone = "1";
      var original = img.dataset.original;
      if (original && img.getAttribute("src") !== original) {
        img.setAttribute("src", original);   // 回退到原图（同一张图，只是没有预览加速）
        return;
      }
      img.classList.add("snet-image-failed"); // 连原图都拿不到：留一个明确的占位而不是破图
    } catch (err) { /* 兜底逻辑本身不允许影响页面 */ }
  };
  // 图片加载结束（成功或失败）时给容器打个标记：CSS 据此收起加载动画。
  // 用于项目详情里点开原图的大图弹窗（原图可能几十 MB，加载期间必须有反馈）。
  window.snetImageReady = function (img) {
    try {
      var host = img && img.closest ? img.closest(".ls-viewer") : null;
      if (host) { host.classList.add("img-ready"); }
    } catch (err) { /* 钩子本身不影响页面 */ }
  };
  // 只更新地址栏（不触发 Blazor 导航）：用于把"当前页/搜索词/展开的文件夹"写进 URL，
  // 刷新后就能恢复到同一处。比 NavigationManager.NavigateTo 更可靠 —— 后者在
  // InteractiveServer + 增强导航下不一定改到地址栏。
  window.snetReplaceUrl = function (url) {
    try { window.history.replaceState(window.history.state, "", url); } catch (err) { /* 地址栏不影响功能 */ }
  };

  const projectLabelKey = projectId => "snet.project.label." + projectId;
  window.snetReadProjectLabelFilter = function (projectId) {
    const address = new URL(window.location.href);
    if (address.searchParams.has("label")) { return address.searchParams.get("label"); }
    try { return localStorage.getItem(projectLabelKey(projectId)); }
    catch { return null; }
  };
  window.snetStoreProjectLabelFilter = function (projectId, value) {
    try {
      if (value) { localStorage.setItem(projectLabelKey(projectId), value); }
      else { localStorage.removeItem(projectLabelKey(projectId)); }
    } catch { /* 浏览器存储不可用时仍可用地址栏恢复。 */ }
  };

  // 在服务器收到 Blazor change 事件之前保存，立即刷新也能恢复这次选择。
  document.addEventListener("change", event => {
    const select = event.target;
    if (!(select instanceof HTMLSelectElement) || select.id !== "project-label-filter" || !select.dataset.projectId) { return; }
    const address = new URL(window.location.href);
    address.searchParams.delete("page");
    if (select.value) { address.searchParams.set("label", select.value); }
    else { address.searchParams.delete("label"); }
    window.snetStoreProjectLabelFilter(select.dataset.projectId, select.value);
    window.snetReplaceUrl(address);
  }, true);
})();
