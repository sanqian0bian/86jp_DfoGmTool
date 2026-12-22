// ---- 礼包 (2016 系列: 账号点券购买 + 邮件发放 + 多买多送账号累计 + 自动在线检测 + 背包优惠券) ----

let giftData = null;
let giftCharacterId = 0;
let giftSelectedTiers = {};
let giftPurchasePending = false;
let giftPollTimer = null;
let giftCouponDialogResolve = null;
let giftCouponDialogKeyHandler = null;

function createGiftRequestId() {
  const time = Date.now().toString(36);
  const chars = 'abcdefghijklmnopqrstuvwxyz0123456789';
  let random = '';
  for (let i = 0; i < 10; i++)
    random += chars[Math.floor(Math.random() * chars.length)];
  return `gift-${time}-${random}`;
}

function giftTabVisible() {
  const page = $('#tab-gifts');
  return !!(page && !page.classList.contains('hidden'));
}

function giftPurchaseAllowed() {
  return !!(giftData
    && giftData.onlineStatusKnown
    && !giftData.characterOnline
    && giftData.purchaseAllowed !== false);
}

function clearGiftPoll() {
  if (giftPollTimer) {
    clearTimeout(giftPollTimer);
    giftPollTimer = null;
  }
}

function giftPollSignature(data) {
  if (!data)
    return '';
  const coupons = (data.coupons || [])
    .map((c) => `${c.itemId}:${Number(c.ownedCount) || 0}`)
    .join(',');
  const counts = (data.families || [])
    .map((f) => `${f.key}:${Number(f.count) || 0}`)
    .join(',');
  return [
    Boolean(data.onlineStatusKnown),
    Boolean(data.characterOnline),
    Boolean(data.purchaseAllowed),
    data.onlineStatusError || '',
    Number(data.cera) || 0,
    coupons,
    counts,
  ].join('|');
}

function scheduleGiftPoll() {
  clearGiftPoll();
  if (!giftData || !currentChar || giftPurchasePending || !giftTabVisible())
    return;
  const epoch = selectEpoch;
  const characterId = currentChar.characterId;
  giftPollTimer = setTimeout(async () => {
    giftPollTimer = null;
    if (!giftData || !currentChar || selectEpoch !== epoch
      || currentChar.characterId !== characterId || giftData.characterId !== characterId
      || giftPurchasePending || !giftTabVisible())
      return;
    try {
      const data = await api(`/api/characters/${characterId}/gifts`);
      if (!giftData || !currentChar || selectEpoch !== epoch
        || currentChar.characterId !== characterId || giftData.characterId !== characterId)
        return;
      if (giftPollSignature(data) !== giftPollSignature(giftData)) {
        giftData = data;
        renderGifts();
      }
    } catch (e) {
      // 自动检测失败时按未知处理, 前端禁用购买; 下个周期继续自动检测
      if (giftData && currentChar && selectEpoch === epoch
        && currentChar.characterId === characterId && giftData.characterId === characterId) {
        giftData.onlineStatusKnown = false;
        giftData.characterOnline = false;
        giftData.purchaseAllowed = false;
        giftData.onlineStatusError = '自动检测失败：' + (e.message || '网络错误');
        renderGifts();
      }
    }
    scheduleGiftPoll();
  }, 3000);
}

function selectedGiftVariant(family) {
  if (!family || !family.available || !family.variants || !family.variants.length)
    return null;
  const selectedTier = giftSelectedTiers[family.key];
  let variant = family.variants.find((v) => v.tier === selectedTier);
  if (!variant)
    variant = family.variants.find((v) => v.tier === 1) || family.variants[0];
  return variant;
}

function giftCouponDiscountAmount(price, coupon) {
  const original = Math.max(0, Number(price) || 0);
  const percent = Math.max(0, Math.min(100, Number(coupon && coupon.discountPercent) || 0));
  return Math.floor(original * percent / 100);
}

function giftCouponFinalPrice(price, coupon) {
  const original = Math.max(0, Number(price) || 0);
  return Math.max(0, original - giftCouponDiscountAmount(original, coupon));
}

function giftEligibleCoupons(family, variant) {
  if (!giftData || !Array.isArray(giftData.coupons) || !family || !variant)
    return [];
  const result = [];
  for (const coupon of giftData.coupons) {
    const ownedCount = Number(coupon.ownedCount) || 0;
    if (ownedCount <= 0)
      continue;
    const familyKeys = coupon.applicableFamilyKeys || [];
    if (!familyKeys.includes(family.key))
      continue;
    const originalPrice = Number(variant.price) || 0;
    const discountAmount = giftCouponDiscountAmount(originalPrice, coupon);
    result.push({
      ...coupon,
      ownedCount,
      originalPrice,
      discountAmount,
      finalPrice: originalPrice - discountAmount,
    });
  }
  result.sort((a, b) =>
    a.finalPrice - b.finalPrice
    || (Number(b.discountPercent) || 0) - (Number(a.discountPercent) || 0)
    || (Number(a.itemId) || 0) - (Number(b.itemId) || 0));
  return result;
}

function giftContentsHtml(contents, emptyText) {
  if (!contents || !contents.length)
    return `<div class="hint gift-contents-empty">${escapeHtml(emptyText || '无内容物数据')}</div>`;
  const chips = contents.map((content) => {
    const count = Number(content.count) > 1 ? ` ×${Number(content.count)}` : '';
    const label = `${content.name}${count}`;
    return `<span class="gift-content-chip" title="${escapeHtml(`ID ${content.itemId} · ${label}`)}">${escapeHtml(label)}</span>`;
  }).join('');
  return `<div class="gift-contents-chips">${chips}</div>`;
}

function giftIncludedCouponsHtml(variant) {
  const included = variant && Array.isArray(variant.includedCoupons) ? variant.includedCoupons : [];
  if (!included.length)
    return '';
  const chips = included.map((coupon) => {
    const effect = coupon.discountLabel
      ? `${coupon.discountLabel}（减 ${Number(coupon.discountPercent) || 0}%）`
      : `减 ${Number(coupon.discountPercent) || 0}%`;
    const label = `${coupon.name}×${Number(coupon.count) || 1}（${effect}）`;
    return `<span class="gift-content-chip gift-included-coupon" title="${escapeHtml(coupon.note || '')}">${escapeHtml(label)}</span>`;
  }).join('');
  return `<div class="gift-included-coupons">
    <span class="gift-included-label">礼包赠券：</span>${chips}
    <span class="hint">优惠券在礼包内容物中，随整包发放，需在游戏内开启礼包后进入主背包。</span>
  </div>`;
}

function giftAvailableCouponHtml(family, variant) {
  const eligible = giftEligibleCoupons(family, variant);
  if (!eligible.length)
    return '';
  const best = eligible[0];
  const extra = eligible.length > 1
    ? `（背包中共有 ${eligible.length} 种可用券，购买时可选择）`
    : '';
  return `<div class="gift-coupon-hint">
    背包中有可用优惠券：<b>${escapeHtml(best.name)}</b> ×${best.ownedCount}，
    券后价 <b>${Number(best.finalPrice).toLocaleString()}</b> 点券
    （原价 ${Number(variant.price).toLocaleString()}，立减 ${Number(best.discountAmount).toLocaleString()}）${extra}
  </div>`;
}

function giftMultiBuyHtml(family) {
  const mb = family.multiBuy;
  if (!mb)
    return '';
  if (!mb.enabled) {
    return `<div class="gift-multibuy">
      <div class="gift-multibuy-head">多买多送</div>
      <div class="hint">${escapeHtml(mb.note || '官方无多买多送奖励')}</div>
    </div>`;
  }
  if (mb.kind === 'invitations') {
    return `<div class="gift-multibuy">
      <div class="gift-multibuy-head">多买多送（花篮邀请函）</div>
      <div class="hint">${escapeHtml(mb.note || '')} 当前账号累计购买 <b>${family.count}</b> 套，累计获得国庆节庆典邀请函 <b>${Number(mb.invitationCount) || 0}</b> 张（每套 ×${Number(mb.invitationsPerPackage) || 0}，随礼包一并发放）。</div>
    </div>`;
  }
  let nextHtml = '';
  if (mb.next) {
    const next = mb.next;
    nextHtml = next.remaining > 0
      ? `下一档：再买 <b>${next.remaining}</b> 套（累计第 ${next.threshold} 套）赠送「<b>${escapeHtml(next.name)}</b>」×${next.count}`
      : `下一套赠送「<b>${escapeHtml(next.name)}</b>」×${next.count}`;
  }
  const rules = (mb.rules || []).map((rule) => `<div class="gift-rule">
      <span class="gift-rule-tier">${escapeHtml(rule.shortLabel)}</span>
      <span class="gift-rule-name">${escapeHtml(rule.name)} ×${rule.count}</span>
      <details class="gift-rule-contents">
        <summary>内容物（${rule.contents ? rule.contents.length : 0}）</summary>
        ${giftContentsHtml(rule.contents, 'PVF 未提供该礼盒的内容物清单')}
      </details>
    </div>`).join('');
  return `<div class="gift-multibuy">
    <div class="gift-multibuy-head">多买多送（按账号累计）</div>
    <div class="gift-multibuy-next">${nextHtml || escapeHtml(mb.note || '')}</div>
    <details class="gift-multibuy-rules">
      <summary>查看各档奖励（${(mb.rules || []).length} 档）</summary>
      <div class="gift-rule-list">${rules}</div>
    </details>
  </div>`;
}

function giftFamilyHtml(family) {
  const variant = selectedGiftVariant(family);
  const purchaseAllowed = giftPurchaseAllowed();
  const variantDisabledAttr = giftPurchasePending ? ' disabled' : '';
  const buyDisabledAttr = (giftPurchasePending || !purchaseAllowed) ? ' disabled' : '';
  const displayPrice = variant ? variant.price : family.price;
  const eligible = variant ? giftEligibleCoupons(family, variant) : [];
  let priceHtml = `<span class="gift-price">${Number(displayPrice).toLocaleString()} 点券</span>`;
  if (variant && eligible.length) {
    priceHtml = `<span class="gift-price">${Number(displayPrice).toLocaleString()} 点券` +
      ` <span class="gift-price-coupon">券后 ${Number(eligible[0].finalPrice).toLocaleString()} 点券</span></span>`;
  }
  let body = '';
  if (!family.available) {
    body = `<div class="hint gift-unavailable">${escapeHtml(family.unavailableReason || '当前职业暂无该礼包版本')}</div>`;
  } else {
    const variantButtons = family.variants.map((v) => {
      const active = variant && v.tier === variant.tier;
      return `<button type="button" class="gift-variant${active ? ' active' : ''}"` +
        ` data-family="${escapeHtml(family.key)}" data-tier="${v.tier}"${variantDisabledAttr}>` +
        `${escapeHtml(v.tierLabel)}</button>`;
    }).join('');
    let buyLabel;
    if (giftPurchasePending)
      buyLabel = '处理中…';
    else if (!purchaseAllowed) {
      buyLabel = (giftData && giftData.onlineStatusKnown)
        ? '角色在线，暂不能购买'
        : '在线状态未知，暂不能购买';
    } else {
      buyLabel = `购买${variant.tierLabel}（${Number(variant.price).toLocaleString()} 点券）`;
    }
    const bonusHint = family.multiBuy && family.multiBuy.enabled && family.multiBuy.kind === 'tiered'
      ? '；多买多送奖励另发独立邮件' : '';
    body = `
      <div class="gift-variants-row">
        <span class="gift-label">颜色</span>
        <div class="gift-variants">${variantButtons}</div>
        <span class="hint">已按当前职业自动匹配：${escapeHtml(variant.jobLabel)}</span>
      </div>
      <div class="gift-item-line">礼包物品：<b>${escapeHtml(variant.name)}</b>` +
        ` <span class="hint">（ID ${variant.itemId}，整包 1 件不拆分）</span></div>
      ${giftAvailableCouponHtml(family, variant)}
      ${giftIncludedCouponsHtml(variant)}
      <details class="gift-contents">
        <summary>查看礼包内容物（${variant.contents ? variant.contents.length : 0} 项）</summary>
        ${giftContentsHtml(variant.contents, 'PVF 未提供该礼包的内容物清单')}
      </details>
      ${giftMultiBuyHtml(family)}
      <div class="row gift-actions">
        <button type="button" class="gift-buy primary" data-family="${escapeHtml(family.key)}"${buyDisabledAttr}>${escapeHtml(buyLabel)}</button>
        <button type="button" class="mini gift-reset" data-family="${escapeHtml(family.key)}"${family.count > 0 && !giftPurchasePending ? '' : ' disabled'}>重置该礼包累计</button>
        <span class="hint">礼包本体通过系统邮件发放到当前角色邮箱${bonusHint}</span>
      </div>`;
  }
  const cardDisabledClass = family.available && !purchaseAllowed ? ' purchase-blocked' : '';
  return `<div class="card gift-card${family.available ? '' : ' unavailable'}${cardDisabledClass}" data-family="${escapeHtml(family.key)}">
    <div class="gift-card-head">
      <div class="gift-title">
        <span class="gift-category">${escapeHtml(family.category)}</span>
        <b>${escapeHtml(family.name)}</b>
        ${priceHtml}
      </div>
      <div class="gift-count">账号累计：<b>${Number(family.count) || 0}</b> 套</div>
    </div>
    <div class="hint gift-note">${escapeHtml(family.note || '')}</div>
    ${body}
  </div>`;
}

function giftCouponSummaryHtml() {
  const coupons = (giftData && Array.isArray(giftData.coupons)) ? giftData.coupons : [];
  const owned = coupons.filter((coupon) => Number(coupon.ownedCount) > 0);
  if (!owned.length) {
    return `<span class="hint">当前角色主背包内没有礼包优惠券；购买对应礼包并开启礼包后可获得下一期优惠券（券随礼包内容物发放）。</span>`;
  }
  const chips = owned.map((coupon) => {
    const count = Number(coupon.ownedCount) || 0;
    const effect = coupon.discountLabel
      ? `${coupon.discountLabel}（减 ${Number(coupon.discountPercent) || 0}%）`
      : `减 ${Number(coupon.discountPercent) || 0}%`;
    const target = coupon.hasApplicableTarget
      ? `可用于：${coupon.applicableLabel}`
      : coupon.applicableLabel;
    const unusableClass = coupon.hasApplicableTarget ? '' : ' unusable';
    return `<span class="gift-coupon-chip${unusableClass}" title="${escapeHtml(coupon.note || '')}">` +
      `<b>${escapeHtml(coupon.name)}</b> ×${count} · ${escapeHtml(effect)} · ${escapeHtml(target)}</span>`;
  }).join('');
  return `<span class="gift-coupon-summary-label">主背包优惠券</span>${chips}`;
}

function renderGifts() {
  const list = $('#gift-list');
  if (!list || !giftData)
    return;
  const ceraEl = $('#gift-cera');
  if (ceraEl)
    ceraEl.innerHTML = `账号点券：<b>${Number(giftData.cera).toLocaleString()}</b>`;
  const statusEl = $('#gift-online-status');
  if (statusEl) {
    const known = Boolean(giftData.onlineStatusKnown);
    const online = Boolean(giftData.characterOnline);
    if (!known) {
      statusEl.className = 'flower-online-status unknown';
      statusEl.textContent = '无法检测角色在线状态：' +
        (giftData.onlineStatusError || '未找到服务端日志 server.log') + '，暂不能购买礼包';
    } else if (online) {
      statusEl.className = 'flower-online-status online';
      statusEl.textContent = '检测到角色在线：请先返回选角界面（角色离线）后再购买礼包';
    } else {
      statusEl.className = 'flower-online-status offline';
      statusEl.textContent = '角色当前离线：可以购买礼包';
    }
  }
  const couponsEl = $('#gift-coupons');
  if (couponsEl)
    couponsEl.innerHTML = giftCouponSummaryHtml();
  const resetAllBtn = $('#btn-reset-all-gifts');
  if (resetAllBtn)
    resetAllBtn.disabled = giftPurchasePending
      || !giftData.families.some((family) => Number(family.count) > 0);

  list.innerHTML = giftData.families.map((family) => giftFamilyHtml(family)).join('');
  list.querySelectorAll('.gift-variant').forEach((button) => {
    button.onclick = () => {
      if (giftPurchasePending) return;
      giftSelectedTiers[button.dataset.family] = Number(button.dataset.tier);
      renderGifts();
    };
  });
  list.querySelectorAll('.gift-buy').forEach((button) => {
    button.onclick = () => buyGift(button.dataset.family);
  });
  list.querySelectorAll('.gift-reset').forEach((button) => {
    button.onclick = () => resetGiftFamily(button.dataset.family);
  });
}

async function loadGifts() {
  if (!currentChar || giftPurchasePending)
    return;
  const list = $('#gift-list');
  if (!list)
    return;
  clearGiftPoll();
  if (giftCouponDialogResolve)
    closeGiftCouponDialog(undefined);
  const epoch = selectEpoch;
  const characterId = currentChar.characterId;
  if (giftCharacterId !== characterId) {
    giftCharacterId = characterId;
    giftData = null;
    giftSelectedTiers = {};
    list.innerHTML = '<div class="card"><div class="hint">礼包数据加载中…</div></div>';
  }
  try {
    const data = await api(`/api/characters/${characterId}/gifts`);
    if (epoch !== selectEpoch || !currentChar || currentChar.characterId !== characterId)
      return;
    giftData = data;
    renderGifts();
    scheduleGiftPoll();
  } catch (e) {
    if (epoch !== selectEpoch || !currentChar || currentChar.characterId !== characterId)
      return;
    giftData = null;
    const statusEl = $('#gift-online-status');
    if (statusEl) {
      statusEl.className = 'flower-online-status unknown';
      statusEl.textContent = '礼包数据加载失败，无法检测角色在线状态';
    }
    const couponsEl = $('#gift-coupons');
    if (couponsEl)
      couponsEl.innerHTML = '';
    list.innerHTML = `<div class="card"><div class="hint err">${escapeHtml(e.message)}</div></div>`;
  }
}

function applyGiftWallet(ceraAfter) {
  const value = Number(ceraAfter);
  if (!Number.isFinite(value))
    return;
  if (currentChar)
    currentChar.wallet.cera = value;
  if (giftData)
    giftData.cera = value;
  const wallet = $('#char-header .wallet');
  if (wallet && currentChar) {
    wallet.textContent = `金币 ${Number(currentChar.wallet.gold).toLocaleString()} · 点券 ${value.toLocaleString()}` +
      ` · SP+${currentChar.bonusSp} TP+${currentChar.bonusTp}`;
  }
}

function giftPurchaseDetailLines(family, variant, coupon, cera, hadCouponChoice) {
  const originalPrice = Number(variant.price) || 0;
  const discountAmount = coupon ? giftCouponDiscountAmount(originalPrice, coupon) : 0;
  const finalPrice = originalPrice - discountAmount;
  const lines = [];
  if (coupon) {
    lines.push(`原价：${originalPrice.toLocaleString()} 点券`);
    lines.push(`使用优惠券：「${coupon.name}」×1（${coupon.discountLabel || '优惠'}，立减 ${discountAmount.toLocaleString()} 点券）`);
    lines.push(`实付：${finalPrice.toLocaleString()} 点券`);
    lines.push(`优惠券数量：${coupon.ownedCount} → ${Math.max(0, coupon.ownedCount - 1)}（从角色主背包扣除）`);
  } else {
    lines.push(`价格：${originalPrice.toLocaleString()} 点券${hadCouponChoice ? '（不使用优惠券）' : ''}`);
  }
  lines.push(`账号点券：${Number(cera).toLocaleString()} → ${(Number(cera) - finalPrice).toLocaleString()}`);
  lines.push(`发放角色：${currentChar.name}`);
  lines.push('礼包本体通过系统邮件发放 1 件（整包不拆分）。');
  if (coupon)
    lines.push(`将从角色主背包扣除「${coupon.name}」×1。`);
  const included = variant.includedCoupons || [];
  if (included.length) {
    const text = included.map((c) => `${c.name}×${Number(c.count) || 1}`).join('、');
    lines.push(`礼包内含：${text}（需在游戏内开启礼包后获得）。`);
  }
  const mb = family.multiBuy;
  if (mb && mb.enabled && mb.kind === 'tiered' && mb.next) {
    const next = mb.next;
    if (next.remaining <= 1) {
      lines.push(`本次购买将触发多买多送：「${next.name}」×${next.count}（另发独立邮件）。`);
    } else {
      const after = Number(family.count) + 1;
      lines.push(`购买后账号累计 ${after} 套，距离下一档还差 ${Math.max(0, next.threshold - after)} 套。`);
    }
  } else if (mb && mb.kind === 'invitations') {
    lines.push(`国庆节庆典邀请函（随礼包内含）：购买后累计 ${(Number(family.count) + 1) * (Number(mb.invitationsPerPackage) || 0)} 张。`);
  }
  return lines;
}

function closeGiftCouponDialog(result) {
  const modal = $('#gift-coupon-modal');
  if (modal) {
    modal.classList.add('hidden');
    modal.onclick = null;
  }
  const optionsEl = $('#gift-coupon-options');
  if (optionsEl) {
    optionsEl.innerHTML = '';
    optionsEl.onchange = null;
  }
  if (giftCouponDialogKeyHandler) {
    document.removeEventListener('keydown', giftCouponDialogKeyHandler);
    giftCouponDialogKeyHandler = null;
  }
  const resolve = giftCouponDialogResolve;
  giftCouponDialogResolve = null;
  if (resolve)
    resolve(result);
}

function giftCouponOptionHtml(option, checked) {
  const effect = option.coupon
    ? `${option.coupon.discountLabel || '优惠'}，立减 ${option.discountAmount.toLocaleString()} 点券，券后 ${option.finalPrice.toLocaleString()} 点券`
    : `原价 ${option.originalPrice.toLocaleString()} 点券`;
  const text = option.coupon
    ? `使用「${option.coupon.name}」×1（${effect}）`
    : `不使用优惠券（${effect}）`;
  const suffix = option.disabled ? ' — 点券不足' : '';
  return `<label class="gift-coupon-option${option.disabled ? ' disabled' : ''}">
    <input type="radio" name="gift-coupon-choice" value="${escapeHtml(option.value)}"${checked ? ' checked' : ''}${option.disabled ? ' disabled' : ''}>
    <span>${escapeHtml(text + suffix)}</span>
  </label>`;
}

function openGiftCouponDialog(family, variant, coupons) {
  const cera = Number(giftData.cera) || 0;
  const originalPrice = Number(variant.price) || 0;
  const modal = $('#gift-coupon-modal');
  if (!modal) {
    const best = coupons.find((c) => Number(c.finalPrice) <= cera);
    if (best && confirm(`检测到背包中有可用优惠券「${best.name}」（${best.discountLabel || '优惠'}，券后 ${Number(best.finalPrice).toLocaleString()} 点券）。\n是否使用优惠券购买「${variant.name}」？\n确定=使用优惠券，取消=不使用优惠券。`))
      return Promise.resolve(best);
    return Promise.resolve(originalPrice <= cera ? null : undefined);
  }
  if (giftCouponDialogResolve)
    closeGiftCouponDialog(undefined);

  const options = coupons.map((coupon) => ({
    value: String(coupon.itemId),
    coupon,
    originalPrice,
    discountAmount: Number(coupon.discountAmount) || 0,
    finalPrice: Number(coupon.finalPrice) || 0,
    disabled: Number(coupon.finalPrice) > cera,
  }));
  options.push({
    value: '',
    coupon: null,
    originalPrice,
    discountAmount: 0,
    finalPrice: originalPrice,
    disabled: originalPrice > cera,
  });
  const defaultOption = options.find((option) => !option.disabled) || null;
  if (!defaultOption)
    return Promise.resolve(undefined);

  const descEl = $('#gift-coupon-desc');
  if (descEl) {
    descEl.innerHTML = `当前角色 <b>${escapeHtml(currentChar.name)}</b> 购买「${escapeHtml(variant.name)}」时，` +
      `检测到主背包内有可用优惠券，请选择是否使用：`;
  }
  const optionsEl = $('#gift-coupon-options');
  optionsEl.innerHTML = options
    .map((option) => giftCouponOptionHtml(option, defaultOption.value === option.value))
    .join('');
  const breakdownEl = $('#gift-coupon-breakdown');
  const confirmBtn = $('#btn-gift-coupon-confirm');
  const cancelBtn = $('#btn-gift-coupon-cancel');

  const updateBreakdown = () => {
    const checked = optionsEl.querySelector('input[name="gift-coupon-choice"]:checked');
    const option = checked ? options.find((item) => item.value === checked.value) : null;
    if (!option || option.disabled) {
      breakdownEl.innerHTML = '<div class="hint">请选择一种购买方式</div>';
      if (confirmBtn) {
        confirmBtn.disabled = true;
        confirmBtn.textContent = '确认购买';
      }
      return;
    }
    const lines = [
      option.coupon ? '使用优惠券购买：' : '不使用优惠券购买：',
      ...giftPurchaseDetailLines(family, variant, option.coupon, cera, true),
    ];
    breakdownEl.innerHTML = lines.map((line) => `<div>${escapeHtml(line)}</div>`).join('');
    if (confirmBtn) {
      confirmBtn.disabled = false;
      confirmBtn.textContent = option.coupon ? '使用优惠券购买' : '不使用优惠券购买';
    }
  };
  optionsEl.onchange = updateBreakdown;
  if (cancelBtn)
    cancelBtn.onclick = () => closeGiftCouponDialog(undefined);
  if (confirmBtn) {
    confirmBtn.onclick = () => {
      const checked = optionsEl.querySelector('input[name="gift-coupon-choice"]:checked');
      const option = checked ? options.find((item) => item.value === checked.value) : null;
      if (!option || option.disabled)
        return;
      closeGiftCouponDialog(option.coupon || null);
    };
  }
  modal.onclick = (event) => {
    if (event.target === modal)
      closeGiftCouponDialog(undefined);
  };
  const keyHandler = (event) => {
    if (event.key === 'Escape') {
      event.preventDefault();
      closeGiftCouponDialog(undefined);
    }
  };
  giftCouponDialogKeyHandler = keyHandler;
  document.addEventListener('keydown', keyHandler);
  updateBreakdown();
  modal.classList.remove('hidden');
  const checkedInput = optionsEl.querySelector('input[name="gift-coupon-choice"]:checked');
  if (checkedInput)
    checkedInput.focus();
  return new Promise((resolve) => {
    giftCouponDialogResolve = resolve;
  });
}

async function buyGift(familyKey) {
  if (giftPurchasePending || !currentChar || !giftData)
    return;
  const characterId = currentChar.characterId;
  const family = giftData.families.find((f) => f.key === familyKey);
  const variant = selectedGiftVariant(family);
  if (!family || !variant) {
    toast('当前职业无法购买该礼包', true);
    return;
  }
  if (!giftPurchaseAllowed()) {
    if (!giftData.onlineStatusKnown)
      toast('无法检测角色在线状态，暂时不能购买礼包；请确认服务端日志正常后重试', true);
    else if (giftData.characterOnline)
      toast('检测到角色当前在线，请先返回选角界面（角色离线）后再购买礼包', true);
    else
      toast('当前状态不能购买礼包，请刷新后重试', true);
    await loadGifts();
    return;
  }
  const cera = Number(giftData.cera) || 0;
  const originalPrice = Number(variant.price) || 0;
  const eligible = giftEligibleCoupons(family, variant);
  let selectedCoupon = null;
  if (eligible.length) {
    const affordableCoupon = eligible.find((coupon) => coupon.finalPrice <= cera);
    const noCouponAffordable = originalPrice <= cera;
    if (!affordableCoupon && !noCouponAffordable) {
      toast(`点券不足：即使使用优惠券「${eligible[0].name}」也需要 ${Number(eligible[0].finalPrice).toLocaleString()} 点券，当前账号点券 ${cera.toLocaleString()}`, true);
      return;
    }
    const choice = await openGiftCouponDialog(family, variant, eligible);
    if (choice === undefined)
      return;
    selectedCoupon = choice;
  }
  const discountAmount = selectedCoupon ? giftCouponDiscountAmount(originalPrice, selectedCoupon) : 0;
  const finalPrice = originalPrice - discountAmount;
  if (finalPrice > cera) {
    toast(`点券不足：需要 ${finalPrice.toLocaleString()} 点券，当前账号点券 ${cera.toLocaleString()}`, true);
    return;
  }
  if (!eligible.length) {
    const lines = [
      `确认使用账号点券购买「${variant.name}」？`,
      ...giftPurchaseDetailLines(family, variant, null, cera, false),
    ];
    if (!confirm(lines.join('\n')))
      return;
  }

  const requestId = createGiftRequestId();
  giftPurchasePending = true;
  clearGiftPoll();
  renderGifts();
  try {
    const result = await post(`/api/characters/${characterId}/gifts/purchase`, {
      familyKey: family.key,
      tier: variant.tier,
      requestId,
      useCoupon: Boolean(selectedCoupon),
      couponItemId: selectedCoupon ? Number(selectedCoupon.itemId) : null,
    });
    if (currentChar && currentChar.characterId === result.characterId)
      applyGiftWallet(result.ceraAfter);
    const parts = [`购买成功：「${result.itemName}」已发送到角色邮箱`];
    if (result.couponUsed) {
      parts.push(`已使用「${result.couponName}」×1 抵扣 ${Number(result.discountAmount).toLocaleString()} 点券，实付 ${Number(result.price).toLocaleString()} 点券，背包剩余优惠券 ${result.couponCountAfter} 张`);
    }
    if (result.includedCoupons && result.includedCoupons.length) {
      parts.push(`礼包内含 ${result.includedCoupons.map((c) => `${c.name}×${c.count}`).join('、')}（开启礼包后获得）`);
    }
    if (result.bonuses && result.bonuses.length) {
      parts.push(`多买多送：${result.bonuses.map((b) => `${b.name}×${b.count}`).join('、')} 已另发邮件`);
    }
    toast(parts.join('；'));
    giftPurchasePending = false;
    await loadGifts();
    if (typeof loadItems === 'function')
      loadItems();
  } catch (e) {
    giftPurchasePending = false;
    if (giftData && currentChar && giftData.characterId === currentChar.characterId)
      renderGifts();
    toast(e.message, true);
    await loadGifts();
  }
}

async function resetGiftFamily(familyKey) {
  if (giftPurchasePending || !currentChar)
    return;
  let family = null;
  if (familyKey && giftData)
    family = giftData.families.find((f) => f.key === familyKey);
  const target = family ? `「${family.name}」` : '本账号全部礼包';
  if (!confirm(`确认重置${target}的累计购买次数？\n仅清零多买多送累计计数，不退还已扣点券，也不会撤回已发放的邮件。`))
    return;
  try {
    const result = await post(`/api/characters/${currentChar.characterId}/gifts/reset`, familyKey ? { familyKey } : {});
    toast(result.message || '已重置礼包累计次数');
    await loadGifts();
  } catch (e) {
    toast(e.message, true);
  }
}
