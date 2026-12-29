function logFailure(stage, detail) {
  if (detail === undefined) console.warn(`[Yomori] ${stage}`);
  else console.warn(`[Yomori] ${stage}`, detail);
}

function initialize(stage, setup) {
  try {
    setup();
  } catch (error) {
    logFailure(stage, error);
  }
}

function requiredElement(root, selector) {
  const element = root.querySelector(selector);
  if (!element) throw new Error(`页面缺少 ${selector}`);
  return element;
}

initialize('初始化导航失败', () => {
  const menu = requiredElement(document, '.menu');
  const navigation = requiredElement(document, '#navigation');
  const header = requiredElement(document, 'header');
  const download = document.querySelector('#download');
  const sectionNav = document.querySelector('.chapters') || navigation;
  const links = [...sectionNav.querySelectorAll('a[href^="#"]')];
  const sections = links.map(link => document.getElementById(link.hash.slice(1)));
  if (sections.some(section => !section)) logFailure('导航链接缺少目标区块', sections.filter(section => !section).length);

  function updateLocation() {
    const threshold = header.offsetHeight + window.innerHeight * 0.2;
    const current = sections.filter(section => section && section.getBoundingClientRect().top <= threshold).pop() || sections[0];
    const inDownload = download && download.getBoundingClientRect().top <= threshold;
    for (const [index, link] of links.entries()) {
      if (sections[index] && sections[index] === current && !inDownload) {
        link.setAttribute('aria-current', 'location');
      } else {
        link.removeAttribute('aria-current');
      }
    }
  }

  menu.addEventListener('click', () => {
    menu.setAttribute('aria-expanded', menu.getAttribute('aria-expanded') !== 'true');
  });
  document.addEventListener('click', event => {
    if (!menu.contains(event.target)) menu.setAttribute('aria-expanded', 'false');
  });
  document.addEventListener('keydown', event => {
    if (event.key === 'Escape' && menu.getAttribute('aria-expanded') === 'true') {
      menu.setAttribute('aria-expanded', 'false');
      menu.focus();
    }
  });
  document.addEventListener('focusin', event => {
    if (!header.contains(event.target)) menu.setAttribute('aria-expanded', 'false');
  });
  window.addEventListener('scroll', updateLocation, { passive: true });
  window.addEventListener('resize', updateLocation);
  updateLocation();
  menu.hidden = false;
});

initialize('初始化主题失败', () => {
  const theme = requiredElement(document, '.theme');
  const themeColor = requiredElement(document, 'meta[name="theme-color"]');
  function setLight(enabled) {
    document.documentElement.classList.toggle('light', enabled);
    theme.title = enabled ? '切换到深色主题' : '切换到浅色主题';
    theme.setAttribute('aria-label', theme.title);
    themeColor.content = getComputedStyle(document.documentElement).getPropertyValue('--paper').trim();
  }
  let light = false;
  try {
    light = localStorage.getItem('yomori-theme') === 'light';
  } catch (error) {
    logFailure('读取保存的主题失败', error);
  }
  setLight(light);
  theme.addEventListener('click', () => {
    const enabled = !document.documentElement.classList.contains('light');
    try {
      theme.dataset.interacted = '';
      setLight(enabled);
    } catch (error) {
      logFailure('切换主题失败', error);
      return;
    }
    try {
      localStorage.setItem('yomori-theme', enabled ? 'light' : 'dark');
    } catch (error) {
      logFailure('保存主题失败', error);
    }
  });
  theme.hidden = false;
});

initialize('初始化功能示例失败', () => {
  if (!document.querySelector('.examples')) return;
  const choices = requiredElement(document, '.choices');
  const buttons = [...choices.querySelectorAll('button')];
  const figures = document.querySelectorAll('.examples figure');
  if (buttons.length !== figures.length || buttons.length === 0) {
    throw new Error(`示例按钮 ${buttons.length} 个，图片 ${figures.length} 张`);
  }
  function selectFeature(selected) {
    buttons.forEach((button, index) => {
      button.setAttribute('aria-pressed', index === selected);
      figures[index].hidden = index !== selected;
    });
  }
  buttons.forEach((button, index) => button.addEventListener('click', () => selectFeature(index)));
  selectFeature(Math.min(1, buttons.length - 1));
  choices.hidden = false;
});

initialize('初始化滚动动画失败', () => {
  if (!('IntersectionObserver' in window) || !matchMedia('(prefers-reduced-motion: no-preference)').matches) return;
  const entrance = new IntersectionObserver(entries => {
    for (const entry of entries) {
      if (!entry.isIntersecting) continue;
      entry.target.classList.add('entered');
      entrance.unobserve(entry.target);
    }
  });
  document.querySelectorAll('.section h2, .examples, .steps li, .packages a').forEach(element => entrance.observe(element));
});

initialize('初始化截图预览失败', () => {
  const viewer = requiredElement(document, 'dialog');
  if (typeof viewer.showModal !== 'function') return;
  const shots = document.querySelectorAll('.shot');
  const titles = [...shots].map(shot => {
    const caption = requiredElement(shot.closest('figure'), 'figcaption');
    return (caption.querySelector('h3') || caption).textContent;
  });
  const image = requiredElement(viewer, 'img');
  const originalLink = requiredElement(viewer, 'a');
  const title = requiredElement(viewer, 'strong');
  const position = requiredElement(viewer, 'span');
  const previous = requiredElement(viewer, '.previous');
  const next = requiredElement(viewer, '.next');
  const close = requiredElement(viewer, '.close');
  const thumbnails = [...shots].map(shot => requiredElement(shot, 'img'));
  let current = 0;
  function selectShot(index) {
    current = (index + shots.length) % shots.length;
    image.src = shots[current].href;
    image.alt = thumbnails[current].alt.replace('放大查看', '');
    originalLink.href = image.src;
    title.textContent = titles[current];
    position.textContent = `${current + 1} / ${shots.length}`;
  }
  image.addEventListener('error', () => logFailure('加载预览截图失败', { index: current + 1 }));
  previous.addEventListener('click', () => selectShot(current - 1));
  next.addEventListener('click', () => selectShot(current + 1));
  viewer.addEventListener('keydown', event => {
    if (event.key === 'ArrowLeft') selectShot(current - 1);
    if (event.key === 'ArrowRight') selectShot(current + 1);
  });
  function openPreview(event, index) {
    if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    try {
      selectShot(index);
      viewer.showModal();
      event.preventDefault();
    } catch (error) {
      logFailure('打开截图预览失败', error);
    }
  }
  document.querySelectorAll('#preview, .screen').forEach(link => {
    link.addEventListener('click', event => openPreview(event, 0));
  });
  shots.forEach((shot, index) => shot.addEventListener('click', event => openPreview(event, index)));
  close.addEventListener('click', () => viewer.close());
  viewer.addEventListener('click', event => {
    if (event.target === viewer) viewer.close();
  });
});

async function refreshDownloads() {
  const timeoutMs = 5000;
  let stage = '初始化版本查询';
  let controller;
  let timer;
  try {
    controller = new AbortController();
    timer = setTimeout(() => controller.abort(), timeoutMs);
    stage = '请求最新正式版';
    const response = await fetch('https://api.github.com/repos/AITNR/Yomori/releases/latest', {
      signal: controller.signal, referrerPolicy: 'no-referrer'
    });
    if (!response.ok) {
      logFailure('查询最新正式版失败', { status: response.status });
      return;
    }
    stage = '读取版本响应';
    const release = await response.json();
    const tag = release?.tag_name;
    if (typeof tag !== 'string' || !/^v\d+\.\d+\.\d+$/.test(tag)) {
      logFailure('最新正式版的版本号格式无效');
      return;
    }
    if (!Array.isArray(release.assets)) {
      logFailure('最新正式版的发布资产列表无效');
      return;
    }
    const version = tag.slice(1);
    const installer = `Yomori-${version}-setup.exe`;
    const portable = `Yomori-winui3-${version}-x64.zip`;
    const missing = [installer, portable].filter(name => !release.assets.some(asset => asset?.name === name));
    if (missing.length !== 0) {
      logFailure('最新正式版缺少下载文件', { tag, missing });
      return;
    }
    stage = '更新下载链接';
    const installerLink = requiredElement(document, '#installer');
    const portableLink = requiredElement(document, '#portable');
    const base = `https://github.com/AITNR/Yomori/releases/download/${tag}/`;
    installerLink.href = base + installer;
    portableLink.href = base + portable;
    document.querySelectorAll('[data-version]').forEach(label => { label.textContent = tag; });
  } catch (error) {
    const timedOut = controller?.signal.aborted;
    logFailure(`${stage}${timedOut ? '超时' : '失败'}`, timedOut ? { timeoutMs } : error);
  } finally {
    clearTimeout(timer);
  }
}

if (document.querySelector('#installer')) refreshDownloads();
