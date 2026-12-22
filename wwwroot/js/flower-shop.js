// ---- 花篮商店 (2016 国庆: 消耗背包内国庆节庆典邀请函兑换商品, 邮件发放) ----

let flowerShopData = null;
let flowerShopCharacterId = 0;
let flowerShopPending = false;
let flowerShopPollTimer = null;

function flowerShopTabVisible() {
  const page = $('#tab-flower-shop');
  return !!(page && !page.classList.contains('hidden'));
}

function flowerShopPurchaseAllowed() {
  return !!(flowerShopData
    && flowerShopData.onlineStatusKnown
    && !flowerShopData.characterOnline
    && flowerShopData.purchaseAllowed !== false);
}

function clearFlowerShopPoll() {
  if (flowerShopPollTimer) {
    clearTimeout(flowerShopPollTimer);
    flowerShopPollTimer = null;
  }
}

function scheduleFlowerShopPoll() {
  clearFlowerShopPoll();
  if (!flowerShopData || !currentChar || flowerShopPending || !flowerShopTabVisible())
    return;
  const epoch = selectEpoch;
  const characterId = currentChar.characterId;
  flowerShopPollTimer = setTimeout(async () => {
    flowerShopPollTimer = null;
    if (!flowerShopData || !currentChar || selectEpoch !== epoch
      || currentChar.characterId !== characterId || flowerShopData.characterId !== characterId
      || flowerShopPending || !flowerShopTabVisible())
      return;
    try {
      const data = await api(`/api/characters/${characterId}/flower-shop`);
      if (!flowerShopData || !currentChar || selectEpoch !== epoch
        || currentChar.characterId !== characterId || flowerShopData.characterId !== characterId)
        return;
      const changed = Boolean(data.onlineStatusKnown) !== Boolean(flowerShopData.onlineStatusKnown)
        || Boolean(data.characterOnline) !== Boolean(flowerShopData.characterOnline)
        || Boolean(data.purchaseAllowed) !== Boolean(flowerShopData.purchaseAllowed)
        || (data.onlineStatusError || '') !== (flowerShopData.onlineStatusError || '');
      if (changed) {
        flowerShopData = data;
        renderFlowerShop();
      }
    } catch (e) {
      // 保留当前显示, 下个周期继续自动检测
    }
    scheduleFlowerShopPoll();
  }, 3000);
}

function createFlowerShopRequestId() {
  const time = Date.now().toString(36);
  const chars = 'abcdefghijklmnopqrstuvwxyz0123456789';
  let random = '';
  for (let i = 0; i < 10; i++)
    random += chars[Math.floor(Math.random() * chars.length)];
  return `flower-${time}-${random}`;
}

function flowerShopItemHtml(item) {
  const disabled = (flowerShopPending || !flowerShopPurchaseAllowed()) ? ' disabled' : '';
  const stateClass = item.affordable ? '' : ' unaffordable';
  return `<div class="flower-item${stateClass}" data-item-id="${item.itemId}">
    <div class="flower-item-head">
      <b class="flower-item-name">${escapeHtml(item.name)}</b>
      <span class="flower-item-id">ID ${item.itemId}</span>
    </div>
    ${item.note ? `<div class="hint flower-item-note">${escapeHtml(item.note)}</div>` : ''}
    <div class="flower-item-foot">
      <span class="flower-price"><b>${Number(item.price)}</b> 邀请函</span>
      <div class="flower-buy-group">
        <input type="number" class="flower-qty" min="1" max="99" value="1" aria-label="兑换数量"${disabled}>
        <button type="button" class="flower-buy primary" data-item-id="${item.itemId}"${disabled}>兑换</button>
      </div>
    </div>
  </div>`;
}

function renderFlowerShop() {
  const list = $('#flower-shop-list');
  if (!list || !flowerShopData)
    return;
  const countEl = $('#flower-count');
  if (countEl) {
    countEl.innerHTML = `背包内「${escapeHtml(flowerShopData.invitationName)}」：` +
      `<b>${Number(flowerShopData.flowerCount).toLocaleString()}</b> 张`;
  }
  const statusEl = $('#flower-online-status');
  if (statusEl) {
    const known = Boolean(flowerShopData.onlineStatusKnown);
    const online = Boolean(flowerShopData.characterOnline);
    if (!known) {
      statusEl.className = 'flower-online-status unknown';
      statusEl.textContent = '无法检测角色在线状态：' + (flowerShopData.onlineStatusError || '未找到服务端日志 server.log') + '，暂不能兑换';
    } else if (online) {
      statusEl.className = 'flower-online-status online';
      statusEl.textContent = '检测到角色在线：请先返回选角界面（角色离线）后再兑换';
    } else {
      statusEl.className = 'flower-online-status offline';
      statusEl.textContent = '角色当前离线：可以兑换';
    }
  }
  const groups = [];
  const byGroup = new Map();
  for (const item of flowerShopData.items) {
    if (!byGroup.has(item.group)) {
      byGroup.set(item.group, []);
      groups.push(item.group);
    }
    byGroup.get(item.group).push(item);
  }
  list.innerHTML = groups.map((group) => `<div class="flower-group">
      <div class="flower-group-head">${escapeHtml(group)}<span class="hint">（${byGroup.get(group).length} 项）</span></div>
      <div class="flower-grid">${byGroup.get(group).map(flowerShopItemHtml).join('')}</div>
    </div>`).join('');
  list.querySelectorAll('.flower-buy').forEach((button) => {
    button.onclick = () => buyFlowerShopItem(Number(button.dataset.itemId));
  });
}

async function loadFlowerShop() {
  if (!currentChar || flowerShopPending)
    return;
  const list = $('#flower-shop-list');
  if (!list)
    return;
  clearFlowerShopPoll();
  const epoch = selectEpoch;
  const characterId = currentChar.characterId;
  if (flowerShopCharacterId !== characterId) {
    flowerShopCharacterId = characterId;
    flowerShopData = null;
    list.innerHTML = '<div class="card"><div class="hint">花篮商店数据加载中…</div></div>';
  }
  try {
    const data = await api(`/api/characters/${characterId}/flower-shop`);
    if (epoch !== selectEpoch || !currentChar || currentChar.characterId !== characterId)
      return;
    flowerShopData = data;
    renderFlowerShop();
    scheduleFlowerShopPoll();
  } catch (e) {
    if (epoch !== selectEpoch || !currentChar || currentChar.characterId !== characterId)
      return;
    flowerShopData = null;
    const statusEl = $('#flower-online-status');
    if (statusEl) {
      statusEl.className = 'flower-online-status unknown';
      statusEl.textContent = '花篮商店加载失败，无法检测角色在线状态';
    }
    list.innerHTML = `<div class="card"><div class="hint err">${escapeHtml(e.message)}</div></div>`;
  }
}

async function buyFlowerShopItem(itemId) {
  if (flowerShopPending || !currentChar || !flowerShopData)
    return;
  const item = flowerShopData.items.find((x) => Number(x.itemId) === Number(itemId));
  if (!item) {
    toast('商品不存在，请刷新页面后重试', true);
    return;
  }
  if (!flowerShopPurchaseAllowed()) {
    if (!flowerShopData.onlineStatusKnown)
      toast('无法检测角色在线状态，暂时不能兑换；请确认服务端日志正常后刷新重试', true);
    else if (flowerShopData.characterOnline)
      toast('检测到角色当前在线，请先返回选角界面（角色离线）后再兑换', true);
    else
      toast('当前状态不能兑换，请刷新后重试', true);
    await loadFlowerShop();
    return;
  }
  const card = document.querySelector(`.flower-item[data-item-id="${itemId}"]`);
  const input = card ? card.querySelector('.flower-qty') : null;
  let count = input ? Math.floor(Number(input.value)) : 1;
  if (!Number.isFinite(count) || count < 1) {
    toast('兑换数量必须为 1', true);
    return;
  }
  if (count > 99) {
    toast('单次兑换数量不能超过 99', true);
    return;
  }
  const total = Number(item.price) * count;
  const available = Number(flowerShopData.flowerCount) || 0;
  if (total > available) {
    toast(`邀请函不足：需要 ${total} 张，当前背包只有 ${available} 张`, true);
    return;
  }
  const lines = [
    `确认兑换「${item.name}」×${count}？`,
    `单价：${Number(item.price)} 张邀请函，合计：${total} 张`,
    `背包内邀请函：${available} → ${available - total}`,
    `发放角色：${currentChar.name}`,
    '系统已检测到角色当前离线；商品通过系统邮件发放到当前角色邮箱。',
  ];
  if (!confirm(lines.join('\n')))
    return;

  const characterId = currentChar.characterId;
  const requestId = createFlowerShopRequestId();
  flowerShopPending = true;
  clearFlowerShopPoll();
  renderFlowerShop();
  try {
    const result = await post(`/api/characters/${characterId}/flower-shop/purchase`, {
      itemId: item.itemId,
      count,
      requestId,
    });
    flowerShopPending = false;
    toast(`兑换成功：「${result.itemName}」×${result.count} 已发送到角色邮箱，剩余邀请函 ${result.flowerAfter} 张；请重新进入角色后从邮箱领取`);
    await loadFlowerShop();
    if (typeof loadItems === 'function')
      loadItems();
  } catch (e) {
    flowerShopPending = false;
    toast(e.message, true);
    await loadFlowerShop();
  }
}
