import '../config/models.dart';
import '../network/api.dart';
import 'device.dart';

/// A review is tied to the bound server, device and original challenge.
class WebLoginReview {
  final Backend _source;
  final String _device, _id, _challenge;
  final DateTime _expires;
  final String clientIp, browser;
  bool _submitted = false;
  String get server => _source.server.url;

  WebLoginReview._(
    this._source,
    this._device,
    this._id,
    this._challenge,
    this._expires,
    this.clientIp,
    this.browser,
  );

  static const _stale = Problem('登录请求已失效，请在网页上刷新二维码后重新扫码');
  static const _unbound = Problem('请先在网页账号安全页绑定这台设备，再扫码登录');

  static Future<WebLoginReview> inspect(Backend? source, Json qr) async {
    if (source == null || source.boundDeviceId.isEmpty) throw _unbound;
    final device = source.boundDeviceId;
    final id = qr['loginId'], challenge = qr['challenge'];
    final expiry = DateTime.tryParse(qr.str('expiresAtUtc'));
    if (qr['v'] != 1 ||
        qr['kind'] != 'pudding_web_login' ||
        id is! String ||
        !RegExp(r'^[a-zA-Z0-9_-]{1,128}$').hasMatch(id) ||
        challenge is! String ||
        challenge.trim().isEmpty ||
        challenge.length > 1024 ||
        expiry == null ||
        !expiry.isUtc ||
        !expiry.isAfter(DateTime.now())) {
      throw _stale;
    }
    if (ServerProfile(qr.str('server')).url != source.server.url) {
      throw const Problem('登录网址与当前服务器不一致，请切换到已绑定的服务器后重新扫码');
    }
    // Treat all display data in an untrusted QR as unverified.
    final data = obj(await source.call('GET', '/api/auth/qr-login/$id/status'));
    if (source.boundDeviceId != device ||
        data['status'] != 'pending' ||
        data.str('loginId', id) != id ||
        data.str('challenge', challenge) != challenge) {
      throw _stale;
    }
    final serverExpiry = DateTime.tryParse(data.str('expiresAtUtc'));
    final end =
        serverExpiry != null && serverExpiry.isBefore(expiry)
            ? serverExpiry
            : expiry;
    if (!end.isAfter(DateTime.now())) throw _stale;
    final ip = data.str('clientIp').trim();
    final browser = data.str('browserSummary', data.str('userAgent')).trim();
    if (ip.isEmpty || browser.isEmpty) {
      throw const Problem('无法核对登录设备，请在网页上刷新二维码或改用账号登录');
    }
    return WebLoginReview._(source, device, id, challenge, end, ip, browser);
  }

  Future<void> submit({
    required bool approve,
    required Future<bool> Function() authenticate,
    required bool Function() active,
  }) async {
    void check() {
      if (!active() ||
          _source.boundDeviceId != _device ||
          !_expires.isAfter(DateTime.now())) {
        throw _stale;
      }
    }

    check();
    if (_submitted) throw _stale;
    _submitted = true;
    if (approve && !await authenticate()) {
      throw const Problem('未通过指纹或面容验证，未授权登录。请重新扫码');
    }
    check();
    final timestamp = utc();
    final body = <String, dynamic>{
      'deviceId': _device,
      'keyAlgorithm': DeviceSigner.algorithm,
      'timestampUtc': timestamp,
      // A refusal is authenticated by the signed POST /reject request only.
      // Never create a login authorization when refusing a request.
      if (approve)
        'signatureBase64': await _source.signer.sign(
          'qr_login:$_id:$_challenge:$_device:$timestamp',
        ),
    };
    check();
    final action = approve ? 'confirm' : 'reject';
    final result = obj(
      await _source.call(
        'POST',
        '/api/auth/qr-login/$_id/$action',
        body: body,
        sensitive: true,
      ),
    );
    if (result['success'] == false ||
        result.containsKey('status') &&
            result['status'] != (approve ? 'confirmed' : 'rejected')) {
      throw _stale;
    }
  }
}
