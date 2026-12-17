// Local replacement for the SDK's remotely served login page. It uses the
// shipped CEF BindingPark IPC; no SDK function or game callback is replaced.
public static class LocalSdkPage
{
    public static readonly LocalSdkCredentialIssuer Issuer = new();
    public static string SessionId => Issuer.Current.RunId;
    // Replaces __ACCOUNTS_CONFIG__; without it the page keeps the previous auto login.
    public static string AccountsConfig(LocalAccountRules rules,bool legacy,(string Name,string Password)? prefill)=>
        Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            revision=rules.Revision,legacy,
            prefill=prefill is { } p?new{name=p.Name,password=p.Password}:null
        }));
    public const string Html = """
        <!doctype html><html lang="de"><meta charset="utf-8">
        <title>RoK – lokales Testkonto</title>
        <style>body{background:#18242d;color:#eee;font:18px system-ui;padding:36px}p{max-width:550px}</style>
        <h1>Lokales Testkonto</h1><p id="status">LocalTester wird über das originale SDK angemeldet.</p>
        <script src="/local-sdk.js?run=__SERVER_SESSION__"></script></html>
        """;
    public const string JavaScript = """
        (() => {
          const status = document.getElementById('status');
          const report = (stage, code = '') => {
            fetch('/local/sdk-observation', {method:'POST',headers:{'Content-Type':'application/json'},
              body:JSON.stringify({stage,code:String(code).slice(0,40)})}).catch(() => {});
          };
          const now = Math.floor(Date.now()/1000);
          const route = window.location.hash.split('?')[0].replace(/[^a-zA-Z0-9_-]/g,'').slice(0,40);
          report('page-route',route);
          report('page-revision','document-v5');
          // local-accounts-v1: base64 JSON from the server; absent = previous page.
          let accounts = null;
          try { accounts = JSON.parse(decodeURIComponent(escape(atob('__ACCOUNTS_CONFIG__')))); } catch (_) { accounts = null; }
          if (route === 'loginSuccessToast') {
            status.textContent = 'Lokales Testkonto angemeldet.';
            return;
          }
          if (route === 'userAgreement') {
            document.querySelector('h1').textContent = 'Lokale Testumgebung';
            status.textContent = 'Der lokale Testdialog wird vorbereitet.';
            const button = document.createElement('button');
            button.id = 'local-agreement-continue';
            button.textContent = 'Lokalen Test fortsetzen';
            button.disabled = true;
            button.style.cssText = 'font:18px system-ui;padding:14px 24px;margin-top:18px';
            document.body.appendChild(button);
            let serial = 100;
            const pending = new Map();
            window.rokAgreementCallback = value => {
              let reply;
              try { reply = typeof value === 'string' ? JSON.parse(value) : value; }
              catch (_) { report('agreement-invalid-callback'); return; }
              const key = `${reply.func}:${String(reply.data?.ext ?? '')}`;
              if (!pending.has(key)) {
                report('agreement-unmatched-callback');
                return;
              }
              const request = pending.get(key);
              pending.delete(key);
              request.resolve(reply);
            };
            const sendNative = (func, fields = {}) => {
              const ext = JSON.stringify(++serial);
              return new Promise(resolve => {
                const key = `${func}:${ext}`;
                pending.set(key,{resolve});
                window.cefQuery({request:'BindingPark:'+JSON.stringify({func,data:{
                  cb_func:'rokAgreementCallback',...fields,ext
                }}),onFailure:code => { pending.delete(key); report('agreement-cef-failure',code); }});
              });
            };
            let attempts = 0;
            const timer = setInterval(async () => {
              if (typeof window.cefQuery !== 'function') {
                if (++attempts >= 40) { clearInterval(timer); report('cef-unavailable'); }
                return;
              }
              clearInterval(timer);
              const reply = await sendNative('LoginInit');
              const common = reply.data?.common;
              if (reply.code !== undefined && reply.code !== 0 || !common || typeof common !== 'object') {
                report('agreement-init-failed',reply.code);
                status.textContent = 'Der Testdialog konnte nicht vorbereitet werden.';
                return;
              }
              // These defaults and fields are the original agreement-page contract.
              const eulaId = common.eula_id || '';
              const eulaVersion = common.eula_version || 0;
              if (typeof eulaId !== 'string' || !Number.isSafeInteger(eulaVersion) || eulaVersion < 0) {
                report('agreement-invalid-fields');
                return;
              }
              status.textContent = 'Dieser Dialog setzt ausschließlich den lokalen Server-Test fort.';
              button.disabled = false;
              report('agreement-ready');
              button.onclick = () => {
                if (button.disabled) return;
                button.disabled = true;
                report('agreement-confirmed');
                // Match the original frontend order: submit the native agreement
                // values, then close this page. Its promise is not awaited there.
                sendNative('OnAcceptUserAgreement',{eula_id:eulaId,eula_version:eulaVersion});
                sendNative('ClosePage');
              };
            },250);
            return;
          }
          if (route !== '' && route !== 'main' && route !== 'limSelectAccount') {
            status.textContent = 'Lokaler SDK-Nebendialog.';
            report('aux-page',route);
            return;
          }
          const result = {code:0,data:{
            app_uid:1, app_token:'__SERVER_APP_TOKEN__', app_token_expire_at:__SERVER_APP_TOKEN_EXPIRES__,
            uid:1, lilith_id:1, account:'LocalTester', access_token:'local-test-access-token',
            gm_openid:'local-test-openid', plat_openid:'local-test-openid', auto_login:0,
            is_reg:false, login_type:0, login_detail_type:0, qr_auto_login:0, qr_mode:0,
            bindings:[],lilith_bindings:[],silence_heartbeat:false,region:'gl',sdk_region:'global',
            identity:{age_level:3,can_play:true,is_adult:true,is_auto_rn:false,is_rn:true,phone_has_verified:true},
            third_party_info:{email:'',name:'LocalTester',open_id:'local-test-openid'},
            ip:'127.0.0.1',svr_time:now
          }};
          const startLogin = (data, account, run) => {
          window.rokLoginCallback = value => {
            let code = '';
            try { const data = typeof value === 'string' ? JSON.parse(value) : value; code = data.code; } catch (_) {}
            report('native-callback',code);
            status.textContent = accounts ? 'Konto wurde an das originale SDK übergeben.' : 'Lokales Testkonto wurde an das originale SDK übergeben.';
          };
          let attempts = 0;
          const timer = setInterval(() => {
            if (typeof window.cefQuery !== 'function') {
              if (++attempts >= 40) { clearInterval(timer); report('cef-unavailable'); }
              return;
            }
            clearInterval(timer);
            // Each original main-document load is a fresh SDK login flow.
            // A game restart can reuse the account token and browser storage.
            // Guard duplicate script loads within this document only.
            if (window.__rokLocalSdkSubmittedRun === run) {
              report('already-submitted',route);
              return;
            }
            window.__rokLocalSdkSubmittedRun = run;
            report('cef-ready');
            window.cefQuery({request:'BindingPark:'+JSON.stringify({func:'LoginSucc',data:{
              cb_func:'rokLoginCallback',account,res:JSON.stringify(data),ext:'{}'
            }}),onSuccess:() => report('cef-success'),onFailure:code => report('cef-failure',code)});
          },250);
          };
          if (!accounts) { startLogin(result.data,'LocalTester','__SERVER_SESSION__'); return; }
          // Account form. The legacy button keeps the agreement button's position.
          report('accounts-revision',accounts.revision);
          document.querySelector('h1').textContent = 'Lokales Konto';
          status.textContent = 'Mit Name und Passwort anmelden oder registrieren.';
          const controls = [];
          const makeButton = (id, text, style) => {
            const element = document.createElement('button');
            element.id = id; element.type = 'button'; element.textContent = text;
            element.style.cssText = style; controls.push(element); return element;
          };
          const lock = value => controls.forEach(element => { element.disabled = value; });
          if (accounts.legacy) {
            const legacy = makeButton('local-agreement-continue','Lokalen Test fortsetzen','font:18px system-ui;padding:14px 24px;margin-top:18px');
            document.body.appendChild(legacy);
            legacy.onclick = () => {
              lock(true); report('account-legacy');
              status.textContent = 'LocalTester wird über das originale SDK angemeldet.';
              startLogin(result.data,'LocalTester','__SERVER_SESSION__');
            };
          }
          const form = document.createElement('div');
          form.style.cssText = 'margin-top:28px;max-width:550px';
          const field = (id, label, type, autocomplete) => {
            const wrap = document.createElement('label');
            wrap.style.cssText = 'display:block;margin-top:12px';
            wrap.textContent = label;
            const input = document.createElement('input');
            input.id = id; input.type = type; input.autocomplete = autocomplete; input.maxLength = 128;
            input.style.cssText = 'display:block;font:18px system-ui;padding:8px;margin-top:4px;width:320px';
            wrap.appendChild(input); form.appendChild(wrap); controls.push(input); return input;
          };
          const nameInput = field('local-account-name','Name','text','username');
          const passwordInput = field('local-account-password','Passwort','password','current-password');
          const actions = document.createElement('div');
          actions.style.cssText = 'margin-top:18px';
          const loginButton = makeButton('local-account-login','Anmelden','font:18px system-ui;padding:12px 22px;margin-right:16px');
          const registerButton = makeButton('local-account-register','Registrieren','font:18px system-ui;padding:12px 22px');
          actions.appendChild(loginButton); actions.appendChild(registerButton);
          form.appendChild(actions); document.body.appendChild(form);
          if (accounts.prefill) {
            nameInput.value = String(accounts.prefill.name || '');
            passwordInput.value = String(accounts.prefill.password || '');
            report('account-prefill','yes');
          }
          // Relative button centres (per mille) let the coordinator click by coordinates.
          requestAnimationFrame(() => controls.filter(element => element.tagName === 'BUTTON').forEach(element => {
            const box = element.getBoundingClientRect();
            report('layout-'+element.id.replace('local-','').replace('agreement-','legacy-').slice(0,25),
              Math.round((box.left+box.width/2)/window.innerWidth*1000)+'-'+Math.round((box.top+box.height/2)/window.innerHeight*1000));
          }));
          const submitAccount = async kind => {
            lock(true); status.textContent = kind === 'register' ? 'Konto wird angelegt …' : 'Anmeldung läuft …';
            let reply = null, body = {};
            try {
              reply = await fetch('/local/account/'+kind,{method:'POST',headers:{'Content-Type':'application/json'},
                body:JSON.stringify({name:nameInput.value,password:passwordInput.value})});
              body = await reply.json();
            } catch (_) { body = {}; }
            if (!reply || !reply.ok || !body.appToken) {
              report('account-'+kind+'-failed',body.code || (reply ? reply.status : 'network'));
              status.textContent = body.message || 'Anmeldung fehlgeschlagen.';
              lock(false); return;
            }
            report('account-'+kind+'-ok');
            status.textContent = body.name+' wird über das originale SDK angemeldet.';
            const uid = Number(body.appUid);
            startLogin({...result.data, app_uid:uid, app_token:body.appToken, app_token_expire_at:body.expiresAt,
              uid, lilith_id:uid, account:body.name, gm_openid:'local-account-'+uid, plat_openid:'local-account-'+uid,
              third_party_info:{email:'',name:body.name,open_id:'local-account-'+uid}}, body.name, body.run);
          };
          loginButton.onclick = () => submitAccount('login');
          registerButton.onclick = () => submitAccount('register');
          report('accounts-ready');
        })();
        """;
}
