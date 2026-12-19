const {
  withAndroidManifest,
  withAppDelegate,
  withDangerousMod,
} = require('@expo/config-plugins');
const fs = require('fs');
const path = require('path');

const NETWORK_SECURITY_XML = `<?xml version="1.0" encoding="utf-8"?>
<network-security-config>
  <!-- Allow plain HTTP ONLY for local private LAN subnets so Azure remains strict HTTPS -->
  <base-config cleartextTrafficPermitted="false" />
  <domain-config cleartextTrafficPermitted="true">
    <domain includeSubdomains="false">localhost</domain>
    <domain includeSubdomains="false">127.0.0.1</domain>
    <domain includeSubdomains="false">192.168.1.152</domain>
  </domain-config>
</network-security-config>
`;

/**
 * Configures Android MainActivity for PiP (supportsPictureInPicture=true)
 * and attaches network_security_config.xml allowing cleartext only for local LAN endpoints.
 */
function withAndroidNetworkConfig(config) {
  config = withAppDelegate(config, (cfg) => {
    const obsoleteOverride = 'override func sourceURL(for bridge: RCTBridge) -> URL? {';
    if (cfg.modResults.contents.includes(obsoleteOverride)) {
      cfg.modResults.contents = cfg.modResults.contents.replace(
        obsoleteOverride,
        'func sourceURL(for bridge: RCTBridge) -> URL? {'
      );
    }
    return cfg;
  });

  config = withAndroidManifest(config, (cfg) => {
    const app = cfg.modResults.manifest.application?.[0];
    if (app) {
      app.$['android:networkSecurityConfig'] = '@xml/network_security_config';
      app.$['android:usesCleartextTraffic'] = 'true';

      const mainActivity = app.activity?.find(
        (a) => a.$['android:name'] === '.MainActivity'
      );
      if (mainActivity) {
        mainActivity.$['android:supportsPictureInPicture'] = 'true';
        mainActivity.$['android:configChanges'] =
          'keyboard|keyboardHidden|orientation|screenSize|screenLayout|smallestScreenSize|uiMode';
      }
    }
    return cfg;
  });

  config = withDangerousMod(config, [
    'android',
    async (cfg) => {
      const xmlDir = path.join(
        cfg.modRequest.platformProjectRoot,
        'app',
        'src',
        'main',
        'res',
        'xml'
      );
      fs.mkdirSync(xmlDir, { recursive: true });
      fs.writeFileSync(
        path.join(xmlDir, 'network_security_config.xml'),
        NETWORK_SECURITY_XML,
        'utf8'
      );
      return cfg;
    },
  ]);

  return config;
}

module.exports = withAndroidNetworkConfig;
