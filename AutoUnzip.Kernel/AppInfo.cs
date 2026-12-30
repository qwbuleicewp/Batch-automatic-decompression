namespace AutoUnzip.Kernel;

/// <summary>全局常量与默认配置（对应 auto_unzip.py 顶部的常量区）。</summary>
public static class AppInfo
{
    public const string AppName = "自动解压软件";
    public const string WindowTitle = "批量自动解压";
    public const string AppVersion = "4.3.0";   // [v4.3.0] 新增系统托盘后台模式（设置-常规「开启系统托盘」）：关闭主窗口仅隐藏前台、低功耗低内存后台驻留；右键 Q 冷启动/已驻留均可入队后台静默解压，完成且无前台窗口时仅在系统托盘闪烁图标；再次双击 exe 经 spool restore 信号恢复前台（同一进程、队列不刷新、不重开程序）；托盘右键退出程序；WM_QUERYENDSESSION/WM_ENDSESSION + Application.SessionEnding 兜底：关机/注销立即终止解压子进程、停表、销毁托盘并退出，绝不弹窗阻止关机；后台空闲 UI 泵休眠（HasPendingWork/WorkStarted 唤醒）、工作线程暂停/空闲统一 Monitor.Wait 500ms 消除空转、SetProcessWorkingSetSize 压缩工作集。[v4.2.10] 修复异名/跨目录分卷组配对成功后仍沿用展开阶段落点导致的套娃：合并整组按「一个包」重算落点与模式（同落点无其它包时到底模式摊入所在子目录、普通模式 into_root；整批仅此一包时摊入拖入根；同落点还有独立包仍 wrap），消除 1111\、25874125842\、1\ 等多余文件夹。[v4.2.9] 修复 v4.2.8 到底模式将异名 zip 分卷主卷（如 1111.zip）误判为 apate 伪装：zip 分卷尾段末尾 01 00 00 00 被读作 maskLen=1 且首/尾单字节经文本兜底被判 txt；ApateSniff 要求 maskLen≥4 且文本样本≥2 字节，BottomExtractor 对已验证的 forcedVolumeGroup 成员跳过伪装识别，分卷组正常解压并按设置清理 .zip/.z01/.z02 全组无残留。[v4.2.8] 修复 v4.2.7 异名 zip 分卷配对误伤正常使用：普通 .zip 只在同目录存在异主干 .z01 分卷时才进分卷预检，否则立即正常解压；异名 zip 分卷仅同目录配对并用 7z 总卷数严格校验（普通 zip 不会被无关 .z01/.z02 抢走）；确认为分卷但缺卷的成员行直接显示「分卷不完整」并指出缺卷号；普通 zip 兜底走正常解压队列。[v4.2.7] 补全传统 zip 分卷（.zip + .zNN）异主干配对：主卷 .zip 编号 0、分卷 .zNN 编号 1..N，异名也能识别为同组并统一改名解压（主卷/中间分卷文件头可能是续接压缩数据而非 PK，故以编号 1 分卷文件头为证据 + 7z/bz 试拼兜底）。[v4.2.6] 四项健壮性优化：① 内存加速 ExtractCore 预检计划改为按条目名计数、长度/CRC 改用 Reader 条目元数据校验，消除对 SharpCompress 遍历顺序的隐含依赖；② VerifyPassword solid 分支优先选「加密且非空」条目，避免错误密码被误判通过；③ 前缀定位 Inspect 缓存增加头尾采样 CRC32 指纹，消除同长度同 mtime 的低概率碰撞；④ 强转加后缀碰撞改为只复制一次源文件、后续 File.Move 改名复用，避免大文件重复复制。本版带数字签名（4.2.5 未签）。[v4.2.5] 修复内存加速解压加密/实体 7Z（及 RAR/多条目整块压缩包）时长时间卡住：SharpMemoryAccel 旧实现逐条目 OpenEntryStream，SharpCompress 实体块每个条目都从块头重新解码（O(n²)），1.5GB / 100+ 文件要解几十分钟；改为前向 Reader 顺序解码一次边解边写环形缓冲（仍按预检计划核对路径/长度/CRC，取消照常响应）；实测 1.56GB / 120 文件加密 7Z 约 14 秒（20MB / 40 文件由 2.0 秒降到 0.23 秒）。[v4.2.4] 修复到底模式下「.zip 内是简单拼接（copy /b）的伪装压缩包视频」无法继续解压/直接结束的问题：① 只读前缀定位器 PrefixStripLocator 取消 1MB 前缀上限（改为 1TB），前缀校验改为只读头 64KB + 尾 16KB 样本，支持真实大视频拼接 ZIP（MP4/MOV、MKV/WebM、AVI、FLV、TS、MPG、RM、WMV 及常见音频）；② 视频后拼接 7z/RAR（签名不在头 64KB）新增「媒体容器边界推算」：MP4/MOV 逐盒遍历、MKV/WebM EBML 长度、AVI/WAV RIFF 长度、FLV 标签遍历、PNG 块遍历、BMP 头长度，定位到视频结尾后再严格校验 7z/RAR 头；只做 O(盒数) 小读取不全文扫描，Inspect 增加按(路径,长度,修改时间)的结果缓存；③ 到底判定把「扩展名是媒体、内容其实是压缩包」的简单拼接文件排除出媒体计数（不再提前判定到底）；④ 强转模式后缀碰撞前按文件头判断内容类型，视频/图片/PDF/文本/程序等明确非压缩格式不再白复制 3 份大文件；⑤ 底层产物换位后 _topOutput 同步更新，修复收尾复核与结果输出路径指向已删除文件的问题。[v4.2.3] 修复 RE(restoreab) 伪装文件无法解压（如 PDF 内嵌 WinZip-AES 加密 ZIP 报 password required / 全部密码候选未命中）：① 主程序 RE 密码候选在「规则密码 → coop → 空密码」后恢复兜底——插件回报密码问题（password_error）时继续尝试优先规则命中 / 文件名与父文件夹括号密码 / 记住的密码 known_passwords / 密码组（使用次数优化）；结构或环境类错误直接结束，不再空转；② re 插件（v0.1.3）新增 pyzipper 流式快路径：AES / ZipCrypto / 普通 ZIP 直接流式读原文件（自带前缀偏移修正，不整读进内存、无需切片），密码错误毫秒级返回并上报 password_error；Bandizip 仅作兜底且报错压成单行、遇密码错立即停止；③ 插件页提示文案同步。[v4.2.2] 设置→常规移除「直接解压到底模式」重复开关（顶部按钮保留）；设置→保存/压缩图片页顶部标注「实验功能（未完善）」；强转模式结构定位未命中时追加 .zip/.rar/.7z 后缀逐一碰撞解压（排除 apate/restoreab 伪装与简易拼接），strong_mode 默认改为关闭（更保守，手动开启强转后生效）。[v4.2.1] 修 bug z+1：SharpMemoryAccel.TryExtractNoPassword 打开损坏包（如伪造 RAR/7z 头的 6 字节假 rar）后，arc.IsEncrypted / entries.Any(IsEncrypted) 的惰性枚举可能再抛 SharpCompress 内部 LINQ「Sequence contains no matching element」，该异常未兜底穿透到 Processor 使整条误判 failed——改为与读目录一致的 try/catch 兜底 Skip 回退常规引擎；tmp/verifyMemAccel 8/8、verifyPwdParallel 11/11（两处 v4.0.x 时代过期断言同步修订）、verifyAdaptiveParallel 279/279。[v4.2.0] 新增资源管理器右键菜单（Q 加入自动解压队列 / W 二级菜单选择插件队列，HKCU 注册、设置→常规开关控制、多选 spool 去抖合并）；新增只读字节前缀定位器 PrefixStripLocator（ZIP EOCD+中央目录+本地头、7z 签名+StartHeader CRC+NextHeader 范围/CRC、RAR4/5 主头+CRC，L>0 校验完整前缀并限 1MB）：默认正常模式也支持 L=0 后缀错/丢与 L>0 copy /b 前缀伪装、前缀分卷首卷（其余卷原样），生成 [L:] 副本补真实后缀交现有 ExtractAndFinish，原文件只读、成功删伪装源、失败保原文件；强转模式去掉三轮改名盲试改为一次结构定位；到底模式流水线 apate→RE→结构定位（简单未加密图片+ZIP统一交结构定位，RE 专注偏移异常与加密包）；设置→常规新增内存加速/并行碰撞密码/不同盘并发/右键菜单开关（调节仍自动识别）。[v4.1.4] 到底模式 apate 命名特征补充：除「压缩包后缀+媒体后缀」（.7z.mp4）外，重复媒体后缀链（.mp4.mp4、.mp4.mp4.mp4）也优先尝试 apate（结构未命中也先试一次，失败回退强转）；仅影响到底模式自动判定，插件页仍对任意文件通用；[v4.1.3] RE(re 解密) 规则收窄：合并文件目前只会伪装成 .pdf、密码 95%+ 为 coop——RE 优先后缀默认只保留 .pdf（旧 settings.json 的旧多后缀默认值启动时自动迁移，其他后缀走 apate 或强转改后缀），RE 密码候选固定 coop → 空密码（优先规则密码最前，不再试密码组/上次密码）；「压缩包后缀+媒体后缀」双重命名（如 .7z.mp4、.zip.mp4，85%+ 是 apate 伪装）优先调用 apate 解除伪装（即使结构识别未命中也会先试一次）；修复到底模式只有队列第一项显示「已到底」：每个队列项收尾时还按本次最终产物（排除原有文件/源文件）复核到底条件，RE 直接还原多文件/多层内层包分批产出后总量达标同样如实显示；[v4.1.2] 加密包内置校验阶段的密码碰撞不再受 password_parallel（默认 2）限制：只验密码不落盘，按 CPU 自适应并发（保留 2 核、上限 8 路，12 核→8 路，扣除在跑任务数，内存 <1GB 强制 1）；外部引擎整包试解仍按 password_parallel 上限；[v4.1.1] 直接拖入单个文件的多文件产物收尾：去掉中间套娃文件夹并归入「原文件名主干」文件夹（45678.mp4 还原出 1589\1.mp4、2.mp4 → 45678\1.mp4、45678\2.mp4，文件保留原名）；保留原有目录与自定义输出规则；[v4.1.0] 内存加速扩展至未加密/加密 ZIP、RAR、7Z、分卷（SharpCompress 解码 + 环形缓冲）：加密包先并行校验密码，命中后内存加速解压一次；超内存门槛或内置解码不支持时仍回退常规引擎；同时修复直接拖入单个文件（含 apate/restoreab 伪装链）解出单文件时出现套娃文件夹+沿用内层名（如 45678.mp4 → 1589\123.mp4）——递归结束后按原文件名主干+实际后缀摊平改名；[v4.0.10] 内存加速不再虚报：仅未加密 ZIP/TAR 会走加速，7Z/RAR/加密包跳过时日志明确写「内存加速不适用，本条走常规引擎：<原因>」（总开关关闭不再逐条打印），并行试解日志改为「内存加速：开·本条不适用」，且并发度不再按解压后大小误限流；同时修复到底模式单文件结果偶发仍叫 1.mp4 的命名问题；[v4.0.9] 到底模式新增「RE 优先后缀」规则（restoreab_priority_suffixes，默认 .pdf/.png/.jpg/…）：命中后缀且全文扫到压缩包签名时最优先交给 re 插件解除伪装（密码默认 coop，绕过「头 64KB+尾 1MB」预筛，内层较大 RAR/7z 不再漏检）；re 插件页可编辑该后缀列表；restoreab 插件超时 120s→600s；[v4.0.8] 修复 re 插件 exe 启动失败：① 重打 mod/restoreab/restoreAB.exe（对齐已知可用的打包参数，去掉多余内嵌数据）；② PluginRunner 兜底——exe 插件启动异常或启动期报错退出（stdout 为空，如 PyInstaller "[PYI-…:ERROR] Could not …"）且插件目录自带 adapter.py 时，自动改用本机 Python 运行 adapter.py --serve（到底模式与插件页都生效）；[v4.0.7] restoreab(RE) 默认密码兜底：优先规则缺少「文件:restoreab:…」或插件页密码为空时，首个候选固定用 re 插件默认密码 coop（优先于空密码/上次密码/密码组），彻底避免到底模式报「重复没有对应的密码」；[v4.0.6] 到底模式 restoreab(RE) 修复：RE 伪装在压缩包内/嵌套多层/扩展名像压缩包/文件夹拖入均能静默还原并递归解压到底；还原产物保留原目录结构避免同名覆盖；re 插件改用更新后的 adapter 重打包（支持 WinZip AES 经 Bandizip 解密）并由主程序传入 app_dir/bz_path，密码依次尝试 restoreab 规则密码 → 空密码 → 上次密码 → 密码组；[v4.0.5] 图片压缩增强：① 解压到指定输出文件夹时，压缩输出文件夹=该指定文件夹下的目标文件夹（如 D:\B\123）；② 内容识别：排除扩展名像图片但内容非图片的文件，以及图片头后追加 ZIP 的简单伪装图片（imgzip 封面伪装文件等）原样保留；[v4.0.4] 新增「设置 → 压缩图片」（CaesiumCLT v1.5.0，默认关闭）：设置页内嵌原版三页 UI（压缩选项 / 图片尺寸 / 输出），解压成功后在 stage 内先压缩 jpg/png/webp/gif 再落点（只接受更小的结果，失败/取消保留原图），imgzip 伪装前预压缩封面（C# ImgZipMaker 与 Python adapter 同步支持），设置页可手动压缩所选图片；保存类默认值改为全关（log_mode=0 不保存运行日志、hash_record_enable=false 不记录哈希、queue_dup_check_enable=false 不开启查重、dup_jump_bat_enable=false 不生成重复.bat）；[v4.0.3] 修复单文件外移回归（落点判断排除尚未删除的原包/分卷）、到底递归与自定义输出递归归档透传、空包/全过滤残留空文件夹、输出目录==源文件夹自嵌套、keep_shell 单文件外移、overwrite 对顶层文件夹内文件不生效；[v4.0.2] 自定义输出目录按来源名归档（单包拖入文件夹用原文件夹名、直接拖压缩包/多包用包名），清理变空的原拖入文件夹；[v4.0.1] 自适应快速碰撞密码（实时内存/CPU/解压后大小动态夹取并发 + 滑动窗口调度）；[v4.0.0] 重大架构变更（x+1）：不同盘有上限并发解压（同盘严格串行、每线程独立 Engine/Processor）、运行内存加速环形缓冲（内置托管解码 ZIP/TAR ≤ 空余内存 80%）、多线程并行碰撞密码、自定义输出位置；[v3.7.7] 暂停立即中断当前包并退回队首、删除 external_tool_* 死配置、拖入展开异步化、大包磁盘空间预检；[v3.7.6] 修 bug z+1（「三不」状态：不保存运行日志、不记录哈希值、主页不开启查重）：① AppController 新增 _stopEpoch 代次与 _precheckJobs 登记，StopAll/Shutdown 原子取消所有「校验中」占位行并阻止分卷预检完成后继续入队解压，修复点终止后仍继续解压或批次永不收尾；② VolumeDetect.FindVolumeGroup 增加目录文件缓存，ExpandDropped/AddPaths 按目录只枚举一次，同目录 80 组分卷展开 337ms → 35ms；③ Processor.ProcessOne 把 DeleteArchive 移到 PlaceExtracted 成功之后，整理失败时原包保留可重试；④ CliEngine.Run 加 60 分钟超时并强杀卡死进程、日志隐藏时不再无谓追加 LogBox、移除空消费的 UiMessage.RowStatus；同步源码到 over/ 最小源码集。[v3.7.5] 把用户当前 settings.json 固化为默认设置（删除配置文件重新打开仍保留这些设置）：strong_mode=true、bottom_mode=true、plugin_enable=true、dup_jump_bat_enable=true、queue_dup_check_enable=true、window_geometry=854x685+384+244、known_passwords=[123]，其余键与当前配置一致；同步源码到 over/ 最小源码集。[v3.7.4] 插件页体验修复：① 内置查重页改为「上部可滚动区 + 底部固定区」，最下面输出文件夹框必定显示，导入/清空/输出按钮位于文件队列与输出框之间；其他插件页统一套纵向滚动条；② 插件窗口标题栏吸附按钮左边新增「关于」按钮，显示当前插件页详细介绍（原页面顶部简介移入）；③ 主窗口插件下拉显示「查重」（去掉「（内置）」后缀，内部键不变）；④ 主页面开启查重时自动把队列里已解压成功的产物补匹配 blake3/sha256 双表（只回填查重列，不重生成 重复.bat），同路径同哈希也算已解压过，Done 先入队避免说明列提醒被覆盖；⑤ 设置面板去掉各页内层 ScrollViewer，外层 SettingsScroller 统一滚轮（内部列表可滚时让给列表，否则滚设置页）。[v3.7.3] 修复 v3.7.2 三处问题：① 打开内置查重页即崩溃——DataTemplate(Func<IServiceProvider, object>) 在 WPF 只会匹配 DataTemplate(object dataType) 构造并抛 ArgumentException，改用 ListBox.DisplayMemberPath + 行样式 ToolTip 绑定；② 设置 → 保存页去掉无效果的「双表独立保存」勾选并精简重复说明，关闭哈希记录总开关时依赖项灰显禁用；③ 总开关关闭时主界面「查重」按钮与队列「查重」列隐藏、内置查重页不出现在主窗口插件下拉（且只跟随总开关、不依赖 plugin_enable），SettingsStore.QueueDupCheckEnabled 受总开关强制关闭。[v3.7.2+] 查重插件二次迭代 + Everything 官方 SDK 直连：① 解压记录拆成 blake3_records.json + sha256_records.json 双表（CRC32 退出判重，旧 unzip_records 一次性迁移）；② 严格 Blake3 AND SHA256 双表判「确认重复」，仅 Blake3 命中（Krokiet 来源）单列「疑似重复」；③ 内置「查重」插件页改为不可删除、设置-插件不显示、仅开启保存时下拉显示；页面上大半队列区（拖入文件/文件夹展开+双哈希、整组全部路径、单击定位/双击打开/自绘四项右键菜单复制·剪切·删除·属性），中间「导入/清空/输出」+「暂停继续/终止」两组按钮，下为输出文件夹区（拖入/手填/选择/打开，空白弹「请确定输出地址！！！」）；输出=先复制后删原文件（回收站）+同步双表路径；④ 内嵌 Everything 官方 SDK Everything64.dll，本机 Everything 后台运行即可直连按名查询/全盘扫描校准在线状态，无 Everything 时只按记录值配对不改在线状态；⑤「重复.bat」降为可选（默认关）。[v3.7.1+] 查明确重复时在本次解压文件夹生成「重复.bat」（最终落点为单文件则跳过）：双击跳转到重复文件当前所在文件夹——用 Everything（es.exe）按重复文件名定位现路径并排除本次解压目录里的新副本，没有 Everything/搜不到时回退到解压记录原文件夹；多个目标文件夹提供序号菜单；设置 → 保存页（原「记录」）新增开关 dup_jump_bat_enable（默认开）；主界面日志栏（自动刷新行）「清除成功日志和队列」前新增「查重」开关按钮、队列「说明」列后新增「查重」列：解压成功后额外开线程用最终解压文件的名字+哈希值匹配解压记录（同名同哈希=已解压过，同哈希异名=有重复，同名异哈希不算解压过，其余未解压过），结果显示在查重列并可悬停看详情；开关状态写入 settings.json 的 queue_dup_check_enable 持久化，未手动切换时默认跟随记录开关（记录开默认开，记录关默认关）。[v3.7.0+] 解压哈希记录 + Krokiet 缓存联动查重：解压成功（开启记录时）按「文件夹名+内部文件名」配对提醒可能重复（≥75% 命中），并由独立线程算 BLAKE3/SHA256/CRC32 与解压记录按「哈希+名字」复核确认重复；新增内核 Hashing（纯 C# BLAKE3）/ KrokietCacheReader（读 Krokiet 全哈希 .bin/.json 缓存）/ HashRecordStore（unzip_records.json+bin 双格式）/ DupCheck（三策略清理分析、名字配对、内置查重页服务，无 es.exe 时跳过 Everything 名字搜索）；设置新增「记录」页（日志保存下拉、记录开关、双格式开关、记录目录、阈值、排查文件夹），内置「查重（内置）」插件页可删除并在记录页恢复。[v3.6.7+] 悬浮球待机表情随到底模式切换：正常 (∧_∧)，到底模式开启换成有干劲的笑脸 (>‿<)；处理中转圈、绿√/黄！/红× 结果图标与其余行为不变；退出悬浮球统一收起设置页回到正常队列页面（仅显式点「设置界面」才打开设置）。[v3.6.6+] 修复落点与分卷分组：同目录已完整的分卷组不再与同名跨目录分卷串组；跨目录分卷组落点改为组内公共父目录；同一落点只有单个包/分卷组时按文件夹名整理（into_root / bottom_root），同落点多个包各自建同名文件夹（wrap）；覆盖只读文件前先清只读属性；[v3.6.5+] 发布方式调整：默认改为「框架依赖单文件」exe（约 0.8MB，直接使用本机已安装的 .NET 8 桌面运行时，不再启动时向 %TEMP% 自解压 100MB+ 原生库，避免部分系统/杀软拦截自解压或扫描大文件导致 exe 双击无反应）；需要免运行时的便携版仍可用 打包.bat full 生成自包含单文件；AppPaths 支持 AUTOUNZIP_DATA_DIR 环境变量覆盖数据目录（调试用，不影响正常使用）；[v3.6.4+] 到底模式改用显式上下文整理：拖入文件夹里的压缩包/分卷固定走 bottom_root，在临时解压目录写入 .auto_unzip_context.txt 记录原拖入文件夹路径与名字，整理时只认该标记——顶层唯一文件夹 v 的内容摊入拖入文件夹 a（a\v\666、667 → a\666、667），平铺后只剩一个文件时按原文件夹名改名为 a.mp4 并删除 a 文件夹（稳定不再出现 a\v\... 或 v.mp4）；设置-过滤页改为窗口级 Preview 拖放拦截（拖到过滤页任意位置、含输入框/列表都能记录哈希，不误入解压队列），并新增「选择文件…」按钮作为兜底记录入口；[v3.6.3+] 修复：拖入文件夹路径带尾斜杠/正斜杠（或名字相似）时被误判 into_parent 导致单文件外移命名失效；过滤页拖放改用 PreviewDragOver/PreviewDrop 并接管 Handled，避免拖到输入框等控件上 FileDrop 被吞导致无法记录哈希；单文件外移日志输出完整目标路径；[v3.6.2+] 修正到底模式拖入文件夹的落点命名：解出单个顶层文件夹时摊平进拖入文件夹（a\v\666、v\667 → a\666、a\667；同名 v\v 也不套娃），摊平后只剩一个文件时外移改名为「拖入文件夹名+后缀」（a.mp4）并删除该文件夹；设置-过滤页支持拖入文件/文件夹记录哈希（拖入不进入解压队列）；[v3.6.1+] 过滤页拖放记录哈希；[v3.6.0+] 新增「直接解压到底模式」：后台静默使用 apate(AT)/restoreab(RE) 插件解除伪装后正常解压，并按强转开/关递归解压到底（媒体达到阈值即停、强转关时跳过非压缩包，不产生二次套娃）；密码候选新增使用次数优化（规则→无密码→上次密码→常用密码按次数降序，同次数按密码本顺序）；规则命中密码成功后自动加入密码组；文件名/文件夹名括号密码默认规则补齐 6 种情形（中英文 4 组合 + 尾部仅前半 + 头部仅后半），成功解压后始终删除文件名/文件夹名中的括号段；[v3.5.0+] 设置面板收起时先提示保存未保存的密码组/规则编辑，再刷新一次设置页与主界面插件下拉（外部新增插件关闭设置后即识别，无需开关「启用插件」）；[v3.4.5+] apate 插件按上游 apate 伪装结构准确识别（尾部长度标记 + 面具头 + 原始文件头），支持还原普通文件（如 新建文本文档.txt.mp4 → 新建文本文档.txt）与多层伪装；apate 插件页拖入非 apate 文件（如仅改名的 新建3.zip.jpg）自动转回主队列；插件页另含回收站选项；[v3.4.4+] 插件页新增拖放安装：拖入带插件接口的 *.exe 自动在 mod/<exe名>/ 生成 plugin.json 并复制 exe；[v3.4.3+] 修复无密码压缩包被显示成规则命中密码（规则/文件名密码排在无密码前时先空密码预试，未加密按无密码处理，不误记密码/不误加密码组）；[v3.4.2+] apate 插件转 GPL-3.0 开源（重建 apate.exe、plugin.json visibility=public）；apate 还原产物直接命名为主干名（剥掉伪装后缀与残留压缩包后缀，不再拼 _还原）；含 3.4.1 全部功能（apate / restoreab 插件页另含回收站选项，随插件界面单独调整，不计入主程序版本号）

    // [v3.4.2+] apate 插件页两行地址提示：原软件（上游）与插件自身仓库
    // 独立 GUI 的同一地址在 mod/apate_reveal/plugin_host.py 的 PLUGIN_PROJECT_URL
    public const string ApateUpstreamUrl = "https://github.com/rippod/apate";
    public const string ApatePluginUrl = "https://github.com/qwbuleicewp/apate_reveal";
    public const string ProjectUrl = "https://github.com/qwbuleicewp/Batch-automatic-decompression";
    public const string Watermark = "开源免费，仅供学习交流；商用侵权后果自负。";
    public const string GmFlagFile = "gm.mode";

    public const string Disclaimer =
        "本项目开源免费，采用 MIT 许可证，仅供学习与交流使用。\n" +
        "任何商业使用或二次分发导致的侵权、纠纷及损失，\n" +
        "均由使用者自行承担，与项目作者无关。";

    /// <summary>MIT 开源许可（完整文本见项目 LICENSE 文件）。</summary>
    public const string License = "MIT License";

    public const string LicenseSummary =
        "MIT 开源许可：任何人可免费使用、复制、修改、合并、发布、分发、再许可及出售本软件副本，" +
        "只需保留上述版权声明与本许可声明。软件按\"现状\"提供，作者不承担任何担保责任。";

    public const string LogFileName = "运行日志.txt";
    public const string SimpleLogName = "简易日志.txt";

    public static readonly string[] LogModeLabels = { "不保存", "简易保存", "完整保存" };
}

/// <summary>默认不解压的安装包/驱动类后缀（强转模式关闭时跳过）。</summary>
public static class FileTypes
{
    public static readonly HashSet<string> SkipByDefaultExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".apk", ".xapk", ".apks", ".aab", ".apkm", ".apkx",
        ".cab", ".msi", ".msix", ".appx", ".msixbundle", ".appxbundle",
    };

    public static readonly HashSet<string> ArchiveExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".001", ".002", ".003", ".004", ".005",
        ".tar", ".gz", ".tgz", ".bz2", ".tbz", ".tbz2", ".xz", ".txz",
        ".cab", ".iso", ".wim", ".zst", ".lz", ".lzma", ".arj", ".lzh", ".ace",
    };

    /// <summary>强转模式依次追加的后缀（顺序即尝试顺序）。</summary>
    public static readonly string[] StrongSuffixes = { ".zip", ".rar", ".7z" };

    /// <summary>文件头识别出的真实格式 → 强转时优先试的后缀。</summary>
    public static readonly Dictionary<string, string> KindSuffix = new()
    {
        ["zip"] = ".zip", ["rar"] = ".rar", ["7z"] = ".7z",
    };

    /// <summary>真实格式 → 还原成文件时该补的后缀。</summary>
    public static readonly Dictionary<string, string> KindExt = new()
    {
        ["zip"] = ".zip", ["rar"] = ".rar", ["7z"] = ".7z", ["gzip"] = ".gz",
        ["bzip2"] = ".bz2", ["xz"] = ".xz", ["cab"] = ".cab", ["zstd"] = ".zst", ["tar"] = ".tar",
    };
}

/// <summary>默认设置（对应 DEFAULT_SETTINGS）。</summary>
public static class DefaultSettings
{
    public static Dictionary<string, object?> Create() => new()
    {
        // [v3.7.5] 按用户当前 settings.json 固化默认值：删除配置文件后仍保留当前这些开关/状态
        // [v4.2.3] 强转模式默认关闭（更保守）：加后缀碰撞等激进尝试仅在手动开启强转后生效
        ["strong_mode"] = false,
        // [v3.6.0+] 直接解压到底模式：静默调用 apate/restoreab 插件解除伪装后正常解压，并逐层递归解压到底
        ["bottom_mode"] = true,
        ["always_on_top"] = true,
        ["auto_refresh"] = 1,
        ["auto_clear_on_drop"] = true,
        // 已移除无读取点的历史死配置：external_tool_enable / external_tool_path / external_tool_args
        ["recycle_bin"] = true,
        ["overwrite"] = true,
        ["keep_on_warning"] = true,
        // [v3.0.0+] 移除 bad_report：坏包不再生成「包名结果.txt」，失败信息只在队列与日志显示
        ["long_name_rule"] = true,
        ["keep_shell"] = false,
        ["extract_android"] = false,
        ["log_mode"] = 0,
        ["filter_delete"] = false,
        ["filter_hashes"] = new List<object>(),
        // [v3.4.1+] 过滤哈希外部记录文件（与 passwords.txt 同风格：一行一个，独立于 settings.json）
        ["filter_file"] = "filter_hashes.txt",
        ["ball_mode"] = false,
        ["ball_size"] = 64,
        ["window_geometry"] = "854x685+384+244",
        ["known_passwords"] = new List<object> { "123" },
        // [v3.6.0+] 密码使用次数优化：记录成功解压密码的使用次数，候选顺序改为 规则→无密码→上次密码→常用密码（次数降序，同次数按密码本顺序）
        ["password_usage_count"] = true,
        ["password_usage"] = new Dictionary<string, object?>(),
        ["password_file"] = "passwords.txt",
        ["priority_rules"] = false,
        ["priority_rules_file"] = "priority_rules.txt",
        ["name_password"] = true,
        ["name_password_add"] = true,
        // [v3.3.0+] 任务三：优先尝试上一次解压成功的密码（默认关）；候选顺序见 PasswordRules.BuildCandidates
        ["last_password_first"] = false,
        ["allow_multi_instance"] = false,
        // [v4.3.0] 设置 → 常规：开启系统托盘（关闭主窗口仅隐藏前台，后台低功耗驻留；再次双击 exe 恢复前台）
        ["tray_enable"] = false,
        ["plugin_enable"] = true,
        ["gm_mode"] = false,
        ["plugin_panel_width"] = 0,
        ["bil_options"] = new Dictionary<string, object?>(),
        ["apate_mode"] = "复制体一键解除",
        // [v3.1.0+] 插件页选项持久化（三-一/三-四）：apate 轮数、平摊整理模式
        ["apate_rounds"] = 5,
        // [v3.4.5+] apate：解除伪装成功后把原伪装文件移入回收站（默认开启，可撤销）
        ["apate_recycle"] = true,
        ["flatten_mode"] = "模式一·正常平摊",
        // [v3.2.0+] imgzip 文件夹打包伪装：压缩成功后删除原文件夹（移入回收站），默认开
        ["imgzip_delete_source"] = true,
        // [v3.4.5+] restoreab：解除伪装成功后把原伪装文件移入回收站，默认关
        ["restoreab_recycle_source"] = false,
        // [v4.1.3] RE(restoreab) 合并文件目前只会伪装成 .pdf：RE 优先规则只认 .pdf（其他后缀走强转改后缀/apate）；
        // 旧版多后缀默认值在 SettingsStore.Load 里自动迁移为本值
        ["restoreab_priority_suffixes"] = ".pdf",
        ["engine_bandizip"] = "",
        ["engine_7z"] = "",
        // [v3.7.0+] 解压哈希记录 + Krokiet 缓存联动查重（[v4.0.4] 保存类开关默认关闭，避免默认写盘/改动用户文件）
        ["hash_record_enable"] = false,
        // 双格式：同时写 unzip_records.json（含 Blake3/SHA256/CRC32）与 Krokiet 同构 .bin（Blake3）
        ["hash_record_dual_format"] = true,
        // 记录目录：空 = 程序数据目录（exe 同目录）；可自定义
        ["hash_record_dir"] = "",
        // 解压完成名字配对提醒阈值（百分比，默认 75）
        ["dup_name_threshold"] = 75,
        // 用户选择要排查（做「新文件」名字配对）的文件夹列表
        ["dup_check_folders"] = new List<object>(),
        // 软件内置的「查重」插件页可删除；删除后置 true，可在设置→记录里恢复
        ["dup_builtin_deleted"] = false,
        // Everything 官方 CLI（es.exe）路径，空 = 自动查找；电脑没有 Everything 时跳过名字搜索
        ["everything_es_path"] = "",
        // [v3.7.1+] 查明确重复时在本次解压文件夹生成「重复.bat」（最终是单文件则跳过），可在此设置开启
        // [v3.7.2+] 降为可选项；[v4.0.4] 保存类开关默认关闭
        ["dup_jump_bat_enable"] = false,
        // [v3.7.1+] 主界面「查重」开关：解压成功后后台用最终产物名字+哈希匹配双表；[v4.0.4] 默认关闭
        ["queue_dup_check_enable"] = false,
        // [不同盘并行] 解压工作线程上限（可选 1 / 2 / 4，默认 4；实际并发受「不同盘」约束，同盘严格串行）
        ["extract_parallel"] = 4,
        // [v4.2.0] 设置 → 常规：不同盘并发解压开关（关闭强制单线程；调节仍由自动识别）
        ["extract_parallel_enable"] = true,
        // [新想法1] 多线程并行碰撞密码的并发上限（1~4，按 CPU 核数与在跑任务数动态夹取）
        ["password_parallel"] = 2,
        // [v4.2.0] 设置 → 常规：多线程并行碰撞密码开关（关闭强制单线程；并发上限仍自动识别）
        ["password_parallel_enable"] = true,
        // [新想法 2] 运行内存加速解压（环形缓冲）：解压后总大小 ≤ 空余内存 80% 时自动启用，默认开
        ["mem_accel_enable"] = true,
        // [v4.2.0] 设置 → 常规：资源管理器右键菜单（Q 加入解压队列 / W 加入插件队列）开关
        ["context_menu_enable"] = true,
        // [第四节 新想法 3] 输出位置：默认按原文件夹输出；取消勾选后使用 output_custom_dir
        ["output_original_dir"] = true,
        ["output_custom_dir"] = "",
        // [v4.0.4+] 设置 → 压缩图片（CaesiumCLT，mod/caesiumclt/caesiumclt.exe）：默认关闭；
        // 开启后解压出的图片先在 stage 压缩再落盘，imgzip 伪装前也先压缩封面图
        ["caesium_enable"] = false,
        ["caesium_lossless"] = false,
        ["caesium_jpeg_quality"] = 50,
        ["caesium_jpeg_chroma"] = "auto",
        ["caesium_jpeg_progressive"] = true,
        ["caesium_png_quality"] = 50,
        ["caesium_png_opt_level"] = 6,
        ["caesium_webp_quality"] = 50,
        ["caesium_keep_metadata"] = false,
        ["caesium_resize_mode"] = "keep",
        ["caesium_resize_value"] = 1920,
        ["caesium_keep_time_created"] = true,
        ["caesium_keep_time_modified"] = true,
        ["caesium_keep_time_accessed"] = true,
        ["caesium_format"] = "original",
        ["caesium_suffix"] = "",
        ["caesium_skip_bigger"] = true,
        ["caesium_keep_structure"] = true,
        ["caesium_same_folder"] = true,
        ["caesium_out_dir"] = "",
        ["caesium_move_original"] = "delete",
        ["caesium_threads"] = 0,
        ["caesium_exe"] = "",
        // 以下两项仅 UI 保存用（CaesiumCLT 不支持 TIFF，不映射到命令行）
        ["caesium_tiff_method"] = "Deflate",
        ["caesium_tiff_level"] = 2,
    };
}
