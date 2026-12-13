const menu = document.querySelector('.menu');
const navigation = document.querySelector('#navigation');
const links = [...navigation.querySelectorAll('a')];
const sections = links.map(link => document.querySelector(link.hash));
const header = document.querySelector('header');
const download = document.querySelector('#download');
menu.hidden = false;

function updateLocation() {
  const threshold = header.offsetHeight + window.innerHeight * 0.2;
  const current = sections.filter(section => section.getBoundingClientRect().top <= threshold).pop();
  for (const [index, link] of links.entries()) {
    if (sections[index] === current && download.getBoundingClientRect().top > threshold) {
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

const theme = document.querySelector('.theme');
function setLight(enabled) {
  document.documentElement.classList.toggle('light', enabled);
  theme.title = enabled ? '切换到深色主题' : '切换到浅色主题';
  theme.setAttribute('aria-label', theme.title);
  document.querySelector('meta[name="theme-color"]').content = getComputedStyle(document.documentElement).getPropertyValue('--paper').trim();
}
try {
  setLight(localStorage.getItem('yomori-theme') === 'light');
} catch {}
theme.addEventListener('click', () => {
  const enabled = !document.documentElement.classList.contains('light');
  setLight(enabled);
  try {
    localStorage.setItem('yomori-theme', enabled ? 'light' : 'dark');
  } catch {}
});
theme.hidden = false;

const choices = document.querySelector('.choices');
const buttons = [...choices.querySelectorAll('button')];
const figures = document.querySelectorAll('.examples figure');
const shots = document.querySelectorAll('.shot');
function selectFeature(selected) {
  buttons.forEach((button, index) => {
    button.setAttribute('aria-pressed', index === selected);
    figures[index].hidden = index !== selected;
  });
}
buttons.forEach((button, index) => button.addEventListener('click', () => selectFeature(index)));
selectFeature(1);
choices.hidden = false;

if ('IntersectionObserver' in window && matchMedia('(prefers-reduced-motion: no-preference)').matches) {
  const entrance = new IntersectionObserver(entries => {
    for (const entry of entries) {
      if (!entry.isIntersecting) continue;
      entry.target.classList.add('entered');
      entrance.unobserve(entry.target);
    }
  });
  document.querySelectorAll('.section h2, .examples, .steps li, .packages a').forEach(element => entrance.observe(element));
}

const viewer = document.querySelector('dialog');
if (typeof viewer.showModal === 'function') {
  const image = viewer.querySelector('img');
  let current = 0;
  function selectShot(index) {
    current = (index + shots.length) % shots.length;
    image.src = shots[current].href;
    image.alt = shots[current].querySelector('img').alt.replace('放大查看', '');
    viewer.querySelector('a').href = image.src;
    viewer.querySelector('strong').textContent = buttons[current].textContent;
    viewer.querySelector('span').textContent = `${current + 1} / ${shots.length}`;
  }
  viewer.querySelector('.previous').addEventListener('click', () => selectShot(current - 1));
  viewer.querySelector('.next').addEventListener('click', () => selectShot(current + 1));
  viewer.addEventListener('keydown', event => {
    if (event.key === 'ArrowLeft') selectShot(current - 1);
    if (event.key === 'ArrowRight') selectShot(current + 1);
  });
  function openPreview(event, index) {
    if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    selectShot(index);
    viewer.showModal();
  }
  document.querySelectorAll('#preview, .screen').forEach(link => {
    link.addEventListener('click', event => openPreview(event, 0));
  });
  shots.forEach((shot, index) => shot.addEventListener('click', event => openPreview(event, index)));
  viewer.querySelector('.close').addEventListener('click', () => viewer.close());
  viewer.addEventListener('click', event => {
    if (event.target === viewer) viewer.close();
  });
}

async function refreshDownloads() {
  const response = await fetch('https://api.github.com/repos/AITNR/Yomori/releases/latest', {
    signal: AbortSignal.timeout(5000), referrerPolicy: 'no-referrer'
  });
  if (!response.ok) return;
  const { tag_name: tag, assets } = await response.json();
  if (!/^v\d+\.\d+\.\d+$/.test(tag)) return;
  const version = tag.slice(1);
  const installer = `Yomori-${version}-setup.exe`;
  const portable = `Yomori-winui3-${version}-x64.zip`;
  if (![installer, portable].every(name => assets.some(asset => asset.name === name))) return;
  const base = `https://github.com/AITNR/Yomori/releases/download/${tag}/`;
  document.querySelector('#installer').href = base + installer;
  document.querySelector('#portable').href = base + portable;
  document.querySelectorAll('[data-version]').forEach(label => { label.textContent = tag; });
}

refreshDownloads().catch(() => {});
