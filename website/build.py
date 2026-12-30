"""Build both language trees for the static Testgram host."""
from pathlib import Path
from shutil import copytree

root = Path(__file__).resolve().parent
out = root / "dist"
copytree(root / "img", out / "img", dirs_exist_ok=True)
github = 'https://github.com/glebxdlolreal/testgram'
windows = 'https://testgramdesktop.xie.su/downloads/Telegram-'
channel = 'https://t.me/testgramrofl'
css = (root / 'style.css').read_text()


def build(ru):
    def t(a, b):
        return a if ru else b

    lang = t('ru', 'en')
    prefix = t('/lang/ru', '')

    def link(path, label, attrs=''):
        if path.startswith('/') and not path.endswith('.apk'):
            path = prefix + path
        return f'<a href="{path}" {attrs}>{label}</a>'

    home = t('Главная', 'Home')
    apps = t('Приложения', 'Apps')
    privacy = t('Данные', 'Privacy')
    news = t('Канал проекта', 'Project channel')
    source = t('Исходный код', 'Source code')
    login = t('Как войти', 'How to sign in')
    nav = {'/':home, '/faq/':'FAQ', '/apps/':apps, '/api-docs/':'API', '/privacy/':privacy}
    description = t('Независимый мессенджер на базе MyTelegram. У Testgram свои серверы, аккаунты и чаты.',
                    'An independent messenger based on MyTelegram. Testgram has its own servers, accounts and chats.')

    def page(path, title, body):
        folder = out / (prefix + path).strip('/')
        folder.mkdir(exist_ok=True, parents=True)
        menu = ''.join(link(url, name, 'aria-current="page"' if url == path else '') for url, name in nav.items())
        alternate = t('', '/lang/ru') + path
        theme = t('Сменить тему','Switch theme')
        html = f"""<!doctype html>
<html lang="{lang}" data-theme="light"><head>
<meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>{title} · Testgram</title>
<meta name="description" content="{description}">
<meta property="og:title" content="{title} · Testgram">
<meta property="og:description" content="{description}">
<meta property="og:image" content="https://testgram.xie.su/img/t_logo_2x.png">
<link rel="icon" href="/img/t_logo_2x.png">
<link rel="alternate" hreflang="{t('en','ru')}" href="https://testgram.xie.su{alternate}">
<style>{css}</style></head>
<body><header><nav>{menu}</nav><div class="tools">
<a id="language" hreflang="{t('en','ru')}" href="{alternate}?setln={t('en','ru')}">{t('EN','RU')}</a>
{link(channel,news,'class="channel"')}
<button hidden type="button" title="{theme}" aria-label="{theme}"></button></div></header>
<main>{body}</main>
<footer>{link('/', 'Testgram')} {link('/faq/#login-and-sms',login)} {link('/apps/#source-code',source)} {link(channel,news)}</footer>
<script>
const button = document.querySelector('button');
const html = document.documentElement;
if (document.cookie.split('; ').includes('stel_theme=dark')) html.dataset.theme = 'dark';
button.hidden = false;
button.onclick = () => {{
  html.dataset.theme = html.dataset.theme === 'dark' ? 'light' : 'dark';
  document.cookie = 'stel_theme=' + html.dataset.theme + '; Path=/; Max-Age=31536000; SameSite=Lax';
}};
document.querySelector('#language').href += location.hash;
</script></body></html>"""
        (folder / 'index.html').write_text(html)

    def section(title, text, anchor=''):
        attr = f' id="{anchor}"' if anchor else ''
        return f'<h2{attr}>{title}</h2><p>{text}</p>'

    android = t('Testgram для Android', 'Testgram for Android')
    desktop = t('Testgram для Windows', 'Testgram for Windows')
    cards = [
        ('send',t('Чаты','Chats'),t('Отправляйте сообщения, фотографии и файлы другим пользователям Testgram.',
                                   'Send messages, photos and files to other Testgram users.')),
        ('connect',t('Группы и каналы','Groups and channels'),t('Обсуждайте планы в группе или ведите канал для подписчиков.',
                                                            'Make plans in a group or publish posts for your subscribers.')),
        ('cloud',t('Свой сервер','Your own server'),t('Серверный код открыт. Можно запустить отдельную сеть со своими аккаунтами.',
                                                'Use the open server code to run a separate network with its own accounts.'))
    ]
    features = ''.join(f'<div><img src="/img/tl_card_{img}.gif" width="144" height="144" alt=""><h3>{title}</h3>{text}</div>'
                       for img,title,text in cards)
    page('/', t('Мессенджер','Messenger'), f"""
    <div class="hero">
    <img width="128" height="128" src="/img/t_logo_2x.png" alt="">
    <h1>Testgram</h1>
    <div class="tag">{t('Независимый мессенджер','Independent messenger')}</div>
    <aside><strong>{t('Скачать Testgram','Get Testgram')}</strong>
    <b>Android</b>{link('/apps/#mobile-apps','APK · Android 6.0+')}
    <b>Windows</b>{link('/apps/#desktop-apps','ZIP · x64 / ARM64')}
    <b>{t('Первый запуск','Getting started')}</b>{link('/faq/#login-and-sms',login)}</aside>
    </div>
    <div class="devices">
    <a href="{prefix}/apps/#mobile-apps"><img src="/img/SiteAndroid_2x.webp" alt=""><span><i></i>{android}</span></a>
    <a href="{prefix}/apps/#desktop-apps"><img src="/img/SiteTDesktop_2x.webp" alt=""><span><i class="win"></i>{desktop}</span></a>
    </div>
    <small>{t('На иллюстрациях показан Telegram. Интерфейс Testgram может отличаться.',
              'Illustrations show Telegram. The Testgram interface may differ.')}</small>
    <div class="intro"><h2>{t('Что такое Testgram?','What is Testgram?')}</h2>
    <p>{description} {t('Проект не связан с командой Telegram.','The project is independent of the Telegram team.')}</p></div>
    <div class="features">{features}</div>
    <div class="intro">{link('/privacy/',t('Как хранятся сообщения','How messages are stored'))}</div>""")

    def article(path, title, content):
        page(path, title, f'<article><h1>{title}</h1>{content}</article>')

    def download(url, label):
        return link(url, label, 'class="download"')

    sources = ' · '.join([link(github, t('Сервер', 'Server')), link(github+'-android','Android'),
                          link(github+'-tdesktop','Desktop')])
    article('/apps/', apps,
        section(android, t('Для Android 6.0 и новее. Откройте APK на телефоне и следуйте подсказкам установщика.',
                           'For Android 6.0 or later. Open the APK on your phone and follow the installer prompts.'), 'mobile-apps')
        + download('/testgram.apk', t('Скачать APK', 'Download APK'))
        + section(desktop, t('Для большинства компьютеров с Intel и AMD выберите x64. Для Windows на ARM выберите ARM64. Распакуйте архив и запустите Telegram-…exe. Это имя файла клиента Testgram.',
                             'Choose x64 for most Intel and AMD PCs, or ARM64 for Windows on ARM. Extract the ZIP and run the Testgram client named Telegram-…exe.'), 'desktop-apps')
        + download(windows+'x64-qt6.zip','Windows x64 · ZIP')
        + download(windows+'arm64-qt6.zip','Windows ARM64 · ZIP')
        + section(t('Другие платформы','Other platforms'),
                  t('Здесь нет сборок для iPhone, iPad, macOS и Linux. Веб-клиент Testgram недоступен.',
                    'This site has no builds for iPhone, iPad, macOS or Linux. The Testgram web client is unavailable.'), 'other')
        + section(source, sources, 'source-code')
        + link('/faq/#login-and-sms',login+' →'))

    article('/faq/', 'FAQ',
        section(t('Можно ли писать в Telegram?', 'Can I message Telegram users?'),
                t('Нет. Вы увидите только чаты Testgram. Друзьям тоже понадобится аккаунт в этой сети.',
                  'No. You will only see Testgram chats. Friends will also need an account on this network.'))
        + section(login, link('/apps/',t('Установите Testgram', 'Install Testgram')) +
                  t(' и введите номер телефона с кодом страны. Проверьте, куда приложение отправило код. Если указан бот в Telegram, откройте ',
                    ' and enter your phone number with the country code. Check where the app sent the code. If it specifies the Telegram bot, open ')
                  + link('https://t.me/gramtestcodebot','@gramtestcodebot')
                  + t('. Вводите код только в приложении, где вы начали вход. Не отправляйте его в чат.',
                      '. Enter the code only in the app where you started signing in. Never send it in a chat.'), 'login-and-sms')
        + section(t('Как сменить номер?', 'How do I change my number?'),
                  t('Откройте свой профиль в настройках Testgram, нажмите на номер и выберите смену номера. Для подтверждения понадобится доступ к новому номеру.',
                    'Open your profile in Testgram settings, select your phone number and choose Change Number. You need access to the new number to confirm the change.'), 'q-how-do-i-change-my-phone-number')
        + section(t('Почему некоторые функции не работают?', 'Why are some features unavailable?'),
                  t('Клиенты основаны на Telegram. В меню могут встречаться функции, которые сервер Testgram поддерживает лишь частично или которые требуют настройки. Например, перевод сообщений зависит от внешнего сервиса.',
                    'The apps are based on Telegram. Some menu items need extra configuration or have partial server support. For example, message translation depends on an external service.'))
        + section(t('Куда сообщить об ошибке?', 'Where can I report a bug?'),
                  t('Выберите репозиторий проекта. Укажите версию, устройство и шаги для повторения ошибки. Уберите из отчёта номера телефонов и личные сообщения.',
                    'Choose the relevant repository. Include the app version, device and steps to reproduce the issue. Remove phone numbers and private messages from your report.')
                  + '<br>' + sources)
        + link('/privacy/',t('Хранение данных и удаление аккаунта','Data storage and account deletion')))

    article('/privacy/', t('Ваши данные в Testgram','Your data in Testgram'),
        section(t('Кто видит переписку?', 'Who can read my chats?'),
                t('Сервер хранит номер телефона, профиль, облачные сообщения и загруженные файлы. MTProto шифрует соединение с сервером. Оператор сервера технически может читать обычные облачные чаты.',
                  'The server stores your phone number, profile, cloud messages and uploaded files. MTProto encrypts the connection to the server. The server operator can read regular cloud chats.'))
        + section(t('Дополнительные сервисы','Optional services'),
                  t('При запросе перевода или расшифровки сервер может передать текст или аудио внешнему поставщику. При получении кода через бота вы также используете Telegram.',
                    'When you request translation or transcription, the server may send text or audio to an external provider. Receiving a code through the bot also involves Telegram.'))
        + section(t('Удаление аккаунта','Account deletion'),
                  t('После удаления аккаунта сервер очищает профиль и завершает сеансы. Ранее отправленные сообщения остаются в чатах. Сроки хранения резервных копий здесь не указаны.',
                    'Deleting an account clears the profile and ends its sessions. Previously sent messages remain in chats. Backup retention periods are unspecified here.'))
        + section(t('Этот сайт','This website'),
                  t('Сайт сохраняет выбранную тему в cookie. Веб-сервер ведёт журнал запросов. Это техническая справка о проекте. Подтверждённой политики оператора на этой странице нет.',
                    'This site stores your theme preference in a cookie. The web server logs requests. This page describes technical behavior. No verified operator policy is provided here.')))

    article('/api-docs/', 'Testgram API',
        section('MTProto 2.0', t('Сервер Testgram основан на MyTelegram и реализует Telegram API Layer 237. Наличие метода в схеме не гарантирует, что он работает на этом сервере.',
                                 'The MyTelegram-based server implements Telegram API Layer 237. A method appearing in the schema does not guarantee support on this server.'))
        + section(t('Регистрация приложения','App registration'),
                  link('https://mytestgram.xie.su/',t('Портал разработчика Testgram','Testgram developer portal')))
        + section(source, sources)
        + section(t('Справка Telegram','Telegram reference'),
                  link('https://corefork.telegram.org/mtproto','MTProto')+' · '+link('https://corefork.telegram.org/schema','TL schema')))


build(False)
build(True)
