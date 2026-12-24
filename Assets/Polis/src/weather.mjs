// 独立城邦的动态昼夜、四季与天气系统（彻底脱离操作系统深浅色主题，仅由游戏内时钟与天气驱动）。
// 支持晴朗（clear）、微风（breezy）、降雨（rain，含 3D 雨滴粒子场）、海雾（fog，含指数雾化）及灯塔夜间旋转光束。
import * as THREE from '../vendor/three.bundle.mjs';

const RAIN_DROPS = 320;
const RAIN_SPAN = 48;
const RAIN_HEIGHT = 26;

/** 根据游戏小时（0..24）计算夜晚权重（0 白天，1 深夜；晨昏 5..8 与 17..21 平滑过渡）。 */
export function nightFactorForHour(hour) {
  const h = ((Number(hour) || 10) % 24 + 24) % 24;
  if (h >= 8 && h <= 17.5) return 0;
  if (h >= 21 || h <= 5) return 1;
  if (h > 5 && h < 8) {
    const t = (h - 5) / 3;
    return 1 - t * t * (3 - 2 * t);
  }
  const t = (h - 17.5) / 3.5;
  return t * t * (3 - 2 * t);
}

/** 季节与天气组合的环境色调微调。 */
export function weatherSunFactor(weather, season) {
  const wMul = weather === 'rain' ? 0.56 : weather === 'fog' ? 0.72 : weather === 'breezy' ? 0.94 : 1.0;
  const sMul = season === 'winter' ? 0.86 : season === 'autumn' ? 0.94 : season === 'summer' ? 1.08 : 1.0;
  return wMul * sMul;
}

export function createWeatherSystem(scene, R) {
  const group = new THREE.Group();
  group.name = 'polis-weather';
  scene.add(group);

  // 3D 细雨粒子场（InstancedMesh，围绕相机目标平铺，零 GC 分配）
  const dropGeo = new THREE.BoxGeometry(0.025, 0.72, 0.025);
  const dropMat = new THREE.MeshBasicMaterial({
    color: 0xcfe2f5,
    transparent: true,
    opacity: 0.45,
    depthWrite: false,
  });
  const rainMesh = new THREE.InstancedMesh(dropGeo, dropMat, RAIN_DROPS);
  rainMesh.frustumCulled = false;
  rainMesh.visible = false;
  group.add(rainMesh);

  const seeds = Array.from({ length: RAIN_DROPS }, (_, i) => ({
    x: (((i * 73.13) % 1) - 0.5) * RAIN_SPAN,
    y: ((i * 37.71) % 1) * RAIN_HEIGHT,
    z: (((i * 19.37) % 1) - 0.5) * RAIN_SPAN,
    speed: 18 + (i % 7) * 1.9,
  }));

  const dummy = new THREE.Object3D();
  // 正交相机距观察点约 300 米：使用按相机距离标定的线性雾，保证海雾呈现约 18–30% 柔和薄纱，绝不白茫/黑屏
  const fog = new THREE.Fog(0xd5dce3, 250, 480);
  const COLOR_DUSK = new THREE.Color(0xffb470);
  const COLOR_DAWN = new THREE.Color(0xffcf9e);
  const COLOR_RAIN = new THREE.Color(0x9cb3c9);
  const COLOR_AUTUMN = new THREE.Color(0xffe1b0);
  let currentWeather = 'clear';
  let currentSeason = 'spring';
  let currentHour = 9.0;
  let nightK = 0;
  let appliedNightK = -1;
  let appliedHour = -1;
  let appliedWeather = null;
  let appliedSeason = null;

  function apply({ hour, season, weather, target, wall, dtMs, lighthouse }) {
    currentHour = Number.isFinite(hour) ? hour : currentHour;
    currentSeason = season ?? currentSeason;
    currentWeather = weather ?? currentWeather;

    const targetNight = nightFactorForHour(currentHour);
    nightK += (targetNight - nightK) * Math.min(1, (dtMs / 1000) * 2.5);
    const skyDirty = Math.abs(nightK - appliedNightK) > 0.0015
      || Math.abs(currentHour - appliedHour) > 0.02
      || currentWeather !== appliedWeather
      || currentSeason !== appliedSeason;
    if (skyDirty) {
      appliedNightK = nightK;
      appliedHour = currentHour;
      appliedWeather = currentWeather;
      appliedSeason = currentSeason;
      R.setNight(nightK);

      // 随季节与天气微调太阳强度与色调
      const mul = weatherSunFactor(currentWeather, currentSeason);
      R.sun.intensity *= mul;
      if (currentHour >= 17 && currentHour <= 20.5 && currentWeather !== 'rain') {
        R.sun.color.lerp(COLOR_DUSK, 0.42);
      } else if (currentHour >= 5.2 && currentHour <= 7.8) {
        R.sun.color.lerp(COLOR_DAWN, 0.36);
      } else if (currentWeather === 'rain') {
        R.sun.color.lerp(COLOR_RAIN, 0.45);
      } else if (currentSeason === 'autumn') {
        R.sun.color.lerp(COLOR_AUTUMN, 0.22);
      }

      // 雾效：按正交相机 300 米距离标定柔和薄雾（前景建筑清晰可读、远景略带海气层次）
      if (currentWeather === 'fog') {
        fog.color.setHex(nightK > 0.5 ? 0x263142 : 0xdde4ea);
        fog.near = 250;
        fog.far = 480;
        scene.fog = fog;
      } else if (currentWeather === 'rain') {
        fog.color.setHex(nightK > 0.5 ? 0x1c2533 : 0xbcc7d2);
        fog.near = 270;
        fog.far = 560;
        scene.fog = fog;
      } else {
        scene.fog = null;
      }
    }

    // 3D 降雨粒子动画
    const raining = currentWeather === 'rain';
    rainMesh.visible = raining;
    if (raining) {
      const cx = target?.x ?? 0;
      const cz = target?.z ?? 0;
      const sec = wall / 1000;
      for (let i = 0; i < RAIN_DROPS; i++) {
        const s = seeds[i];
        const y = ((s.y - sec * s.speed) % RAIN_HEIGHT + RAIN_HEIGHT) % RAIN_HEIGHT;
        dummy.position.set(cx + s.x + (RAIN_HEIGHT - y) * 0.09, y, cz + s.z);
        dummy.rotation.set(0, 0, -0.09);
        dummy.updateMatrix();
        rainMesh.setMatrixAt(i, dummy.matrix);
      }
      rainMesh.instanceMatrix.needsUpdate = true;
    }

    // 港口法罗斯灯塔真实旋转照明：白天严格熄灯不工作，仅在入夜后点亮焰心、透镜与旋转聚光灯（无黑框 Sprite、无实体圆锥）
    if (lighthouse?.userData?.beamPivot) {
      const lightStrength = nightK;
      const active = lightStrength > 0.03;
      if (active) {
        lighthouse.userData.beamPivot.rotation.y = (wall / 1000) * 0.55;
      }
      if (lighthouse.userData.spotLight) {
        lighthouse.userData.spotLight.intensity = active ? lightStrength * 160 : 0;
        lighthouse.userData.spotLight.visible = active;
      }
      if (lighthouse.userData.lanternLight) {
        lighthouse.userData.lanternLight.intensity = active ? lightStrength * 22 : 0;
        lighthouse.userData.lanternLight.visible = active;
      }
      if (lighthouse.userData.flame) {
        lighthouse.userData.flame.visible = active;
      }
      if (lighthouse.userData.flameMat) {
        lighthouse.userData.flameMat.emissiveIntensity = active ? 1.8 + lightStrength * 3.4 : 0;
      }
      if (lighthouse.userData.lensMat) {
        lighthouse.userData.lensMat.emissiveIntensity = active ? 0.9 + lightStrength * 2.2 : 0;
      }
      if (lighthouse.userData.beamMat && 'opacity' in lighthouse.userData.beamMat && lighthouse.userData.beamMat !== lighthouse.userData.lensMat) {
        lighthouse.userData.beamMat.opacity = active ? lightStrength * 0.46 : 0;
      }
    }

    return {
      nightK,
      isRain: raining,
      windMultiplier: currentWeather === 'breezy' ? 2.4 : raining ? 1.7 : 1.0,
    };
  }

  function dispose() {
    scene.remove(group);
    dropGeo.dispose();
    dropMat.dispose();
  }

  return {
    apply,
    dispose,
    get nightK() { return nightK; },
    get weather() { return currentWeather; },
    get season() { return currentSeason; },
  };
}
