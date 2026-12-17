## 云手机 Web 管理

下载本仓库的 `compose.yaml`，在同目录创建仅自己可读的 `.env`。将以下占位符全部替换为自己的配置，管理密码为独立的 6 位数字，支持前导零。

```dotenv
APP_USER='天翼云账号'
APP_PASSWORD='天翼云密码'
DEVICECODE='已绑定的设备码'
CTYUN_PHONE_NAME='云智手机'
CTYUN_ADMIN_PIN='六位数字'
```

```sh
chmod 600 .env
docker compose pull
docker compose up -d
```

访问 `http://宿主机IP:8080`，输入管理密码，点击“获取验证码”。按提示输入图片字符，首次绑定时还需输入短信验证码。页面显示最近握手时间。退出管理页不会停止保活。

- Compose 默认映射所有网卡。仅在可信网络使用 HTTP，跨公网请通过 HTTPS 反向代理或 VPN 访问，并限制直连端口。连续输错 5 次后暂停管理登录 5 分钟。新登录会替换旧管理会话。
- Web 模式不调用第三方验证码识别服务。按设备显示名精确匹配，默认只连接“云智手机”。
- `CTYUN_DATA_DIR=/data` 在命名卷中保存用账号密码派生密钥加密的登录会话。重启时用设备列表验证，失败时回到网页登录。更换账号、密码或设备码后需要重新登录。服务端会话失效且无法获取设备状态时，可执行 `docker compose restart` 重新验证。
- 已有容器需设置 `CTYUN_ADMIN_PIN`、映射 `8080:8080`、设置 `CTYUN_DATA_DIR=/data` 并挂载持久卷，再重建容器。请勿同时运行两个保活实例。

### windows用户直接下载Releases执行即可。

首次登录需要绑定新设备接收验证码,windows生成的设备信息在DeviceCode.txt文件中

### Docker 终端模式（未设置 CTYUN_ADMIN_PIN）
> :warning: **提示：** docker第一次运行不要后台执行，不要加-d运行，要添加-it， 第一次软件会生成一个新的设备信息，需要接收短信来进行风控校验，需手动输入，提示设备 **保活任务启动** 即可后台运行。

设备号DEVICECODE是web_加上随机32大小写字母数字_
例如 **web_L53itptDslz6manpE8Uq2Op1OEoKi85t** 
不要填写案例，请自己生成或更改上方案例

Linux 可使用以下代码生成
```
echo "web_$(cat /dev/urandom | tr -dc 'a-zA-Z0-9' | fold -w 32 | head -n 1)"
```
```
//第一次初始化运行这个。
docker run -it \
  --name ctyun \
  -e APP_USER="你的账号" \
  -e APP_PASSWORD='你的密码' \
  -e DEVICECODE='设备Id' \
  -e CTYUN_PHONE_NAME="云智手机" \
  ccr.ccs.tencentyun.com/nanxun111/ctyun:latest

```

```
//第一次运行不要加-d
docker run -d \
  --name ctyun \
  -e APP_USER="你的账号" \
  -e APP_PASSWORD='你的密码' \
  -e DEVICECODE='设备Id' \
  -e CTYUN_PHONE_NAME="云智手机" \
  ccr.ccs.tencentyun.com/nanxun111/ctyun:latest

```
### 查看日志检查是否登录并连接成功。

```
docker logs -f ctyun

```


验证码识别api方案来自 https://github.com/sml2h3/ddddocr
