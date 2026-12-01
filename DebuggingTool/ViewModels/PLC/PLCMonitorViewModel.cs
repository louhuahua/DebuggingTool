using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;
using Avalonia.Threading;
using DebuggingTool.Database;
using DebuggingTool.Database.Entity;
using DebuggingTool.Model;
using DebuggingTool.PLC;
using DebuggingTool.Services;
using ReactiveUI;
using RxVoid = ReactiveUI.Primitives.RxVoid;
using ReactiveUI.SourceGenerators;
using S7.Net;

namespace DebuggingTool.ViewModels
{
    public partial class PLCMonitorViewModel : ReactiveObject
    {
        private readonly IVibrationService _vibrationService;
        private readonly S7Service s7Service = new();
        private long loadVersion;

        public ReactiveCommand<RxVoid, RxVoid> LoadedCommand { get; set; }
        public ReactiveCommand<RxVoid, RxVoid> ExpandCommand { get; set; }
        public ReactiveCommand<RxVoid, RxVoid> ReplaceCommand { get; set; }
        public ReactiveCommand<RxVoid, Task> AddCommand { get; set; }
        public ReactiveCommand<RxVoid, Task> EditCommand { get; set; }
        public ReactiveCommand<RxVoid, Task> RemoveCommand { get; set; }
        public ReactiveCommand<RxVoid, Task> WriteCommand { get; set; }
        public ReactiveCommand<bool, Task> WriteBitCommand { get; set; }

        [Reactive]
        public partial List<PLCConfig> Configs { get; set; }

        [Reactive]
        public partial PLCConfig SelectedConfig { get; set; }

        [Reactive]
        public partial List<MonitorItem> MonitorItems { get; set; } = [];

        [Reactive]
        public partial MonitorItem EditingMonitorItem { get; set; }

        [Reactive]
        public partial MonitorItem SelectedMonitorItem { get; set; }

        [Reactive]
        public partial bool Expanded { get; set; }

        [Reactive]
        public partial bool Monitoring { get; set; }

        public VarType[] VarTypes { get; } =
        [
            VarType.Bit, VarType.Byte, VarType.Int, VarType.Word, VarType.DInt, VarType.DWord,
            VarType.Real, VarType.LReal, VarType.String, VarType.S7String, VarType.Timer, VarType.Counter
        ];

        [Reactive]
        public partial bool PointsReady { get; set; }

        [Reactive]
        public partial bool Connected { get; set; }

        [Reactive]
        public partial bool SendLog { get; set; }

        [Reactive]
        public partial string WriteValue { get; set; } = string.Empty;

        public PLCMonitorViewModel(IVibrationService vibrationService)
        {
            _vibrationService = vibrationService;

            #region 监控属性
            System.ObservableExtensions.Subscribe(
                this.WhenAnyValue(x => x.Expanded),
                item =>
                {
                    if (item)
                    {
                        Monitoring = false;
                    }
                });

            s7Service.LogReceived += msg => Dispatcher.UIThread.Post(() => OnLogRecived(msg));
            s7Service.ConnectionStatusChanged += _ => Dispatcher.UIThread.Post(UpdateConnectionState);

            this.WhenAnyValue(x => x.Monitoring).Subscribe(async enabled =>
            {
                Connected = false;
                try
                {
                    if (enabled && PointsReady && SelectedConfig != null)
                    {
                        await s7Service.StartAsync(SelectedConfig, MonitorItems);
                    }
                    else
                    {
                        await s7Service.StopAsync();
                    }
                }
                catch (Exception ex)
                {
                    Monitoring = false;
                    MessageBus.Current.SendMessage(new SnackBarMessage($"PLC 监控失败：{ex.Message}", 3));
                }
            });

            this.WhenAnyValue(x => x.SelectedConfig).Subscribe(async config =>
            {
                EditingMonitorItem = new MonitorItem { DB = config?.DBNumber ?? 1, PLCConfigId = config?.Id ?? default };
                await LoadMonitorItems();
            });
            #endregion

            #region 初始化命令
            LoadedCommand = ReactiveCommand.CreateFromTask(Initialize);
            ExpandCommand = ReactiveCommand.Create(() =>
            {
                Expanded = !Expanded;
                _vibrationService?.Vibrate();
            });
            ReplaceCommand = ReactiveCommand.Create(() =>
            {
                _vibrationService?.Vibrate();
                Expanded = true;
                EditingMonitorItem = new MonitorItem
                {
                    Id = SelectedMonitorItem.Id,
                    PLCConfigId = SelectedMonitorItem.PLCConfigId,
                    Name = SelectedMonitorItem.Name,
                    DataType = SelectedMonitorItem.DataType,
                    VarType = SelectedMonitorItem.VarType,
                    DB = SelectedMonitorItem.DB,
                    StartByteAdr = SelectedMonitorItem.StartByteAdr,
                    BitAdr = SelectedMonitorItem.BitAdr,
                    Count = SelectedMonitorItem.Count,
                };
            });
            AddCommand = ReactiveCommand.CreateFromTask<RxVoid, Task>(async _ =>
            {
                try
                {
                    _vibrationService?.Vibrate();
                    if (SelectedConfig == null)
                    {
                        MessageBus.Current.SendMessage(
                            new SnackBarMessage($"请先选择PLC配置", 3)
                        );
                        return Task.CompletedTask;
                    }

                    EditingMonitorItem.Id = Guid.NewGuid();
                    EditingMonitorItem.PLCConfigId = SelectedConfig.Id;
                    NormalizeEditingMonitorItem();
                    await DB.Client.InsertAsync(EditingMonitorItem);
                    await LoadMonitorItems();
                }
                catch (Exception ex)
                {
                    MessageBus.Current.SendMessage(
                        new SnackBarMessage($"添加监控项出错：{ex.Message}", 3)
                    );
                }
                return Task.CompletedTask;
            });
            EditCommand = ReactiveCommand.CreateFromTask<RxVoid, Task>(async _ =>
            {
                try
                {
                    _vibrationService?.Vibrate();
                    if (SelectedConfig == null)
                    {
                        MessageBus.Current.SendMessage(
                            new SnackBarMessage($"请先选择PLC配置", 3)
                        );
                        return Task.CompletedTask;
                    }

                    var existingItem = await DB.Client.FindAsync<MonitorItem>(
                        EditingMonitorItem.Id
                    );
                    if (existingItem == null)
                    {
                        MessageBus.Current.SendMessage(
                            new SnackBarMessage($"无法保存修改，不存在该项", 3)
                        );
                        return Task.CompletedTask;
                    }
                    if (EditingMonitorItem.PLCConfigId != SelectedConfig.Id || existingItem.PLCConfigId != SelectedConfig.Id)
                        throw new InvalidOperationException("点位与当前配置不匹配");
                    NormalizeEditingMonitorItem();
                    await DB.Client.UpdateAsync(EditingMonitorItem);
                    await LoadMonitorItems();
                }
                catch (Exception ex)
                {
                    MessageBus.Current.SendMessage(
                        new SnackBarMessage($"修改PLC配置出错：{ex.Message}", 3)
                    );
                }
                return Task.CompletedTask;
            });

            RemoveCommand = ReactiveCommand.CreateFromTask<RxVoid, Task>(async _ =>
            {
                try
                {
                    if (SelectedMonitorItem == null)
                    {
                        MessageBus.Current.SendMessage(new SnackBarMessage($"请先选择任意一项", 3));
                        return Task.CompletedTask;
                    }

                    _vibrationService?.Vibrate();
                    await DB.Client.DeleteAsync(SelectedMonitorItem);
                    await LoadMonitorItems();
                }
                catch (Exception ex)
                {
                    MessageBus.Current.SendMessage(
                        new SnackBarMessage($"删除PLC配置出错：{ex.Message}", 3)
                    );
                }
                return Task.CompletedTask;
            });

            var canWrite = this.WhenAnyValue(x => x.Connected, x => x.SelectedMonitorItem,
                (connected, point) => connected && point != null && point.ConfigurationError == null);
            var canWriteBit = this.WhenAnyValue(x => x.Connected, x => x.SelectedMonitorItem,
                (connected, point) => connected && point != null && point.VarType == VarType.Bit && point.ConfigurationError == null);
            WriteCommand = ReactiveCommand.CreateFromTask<RxVoid, Task>(async _ =>
            {
                await WriteSelectedAsync(WriteValue ?? string.Empty);
                return Task.CompletedTask;
            }, canWrite);
            WriteBitCommand = ReactiveCommand.CreateFromTask<bool, Task>(async value =>
            {
                await WriteSelectedAsync(value.ToString());
                return Task.CompletedTask;
            }, canWriteBit);
            #endregion
        }

        private async Task WriteSelectedAsync(string value)
        {
            var point = SelectedMonitorItem;
            var config = SelectedConfig;
            if (!Connected || config == null || point == null || point.ConfigurationError != null ||
                !MonitorItems.Contains(point)) return;
            _vibrationService?.Vibrate();
            try
            {
                await s7Service.WriteAsync(config.Id, point, value);
                MessageBus.Current.SendMessage(new SnackBarMessage($"已写入 {config.Name} / {point.FullAddress}：{value}", 1));
            }
            catch (Exception ex)
            {
                MessageBus.Current.SendMessage(new SnackBarMessage($"PLC 写入失败：{ex.Message}", 3));
            }
        }

        private async Task Initialize()
        {
            try
            {
                Configs = await DB.Client.Table<PLCConfig>().ToListAsync();
                SelectedConfig = Configs.FirstOrDefault();
            }
            catch (Exception ex)
            {
                MessageBus.Current.SendMessage(new SnackBarMessage($"加载 PLC 配置失败：{ex.Message}", 3));
            }
        }

        private async Task LoadMonitorItems()
        {
            long version = ++loadVersion;
            var config = SelectedConfig;
            Connected = false;
            PointsReady = false;
            Monitoring = false;
            SelectedMonitorItem = null;
            MonitorItems = [];
            if (config == null) return;
            try
            {
                var items = await DB.Client.Table<MonitorItem>().Where(i => i.PLCConfigId == config.Id).ToListAsync();
                if (version != loadVersion) return;
                foreach (var item in items)
                {
                    try
                    {
                        S7PlcExtension.GetPointLength(item);
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                    {
                        item.ConfigurationError = ex.Message;
                        item.Value = $"配置无效：{ex.Message}";
                    }
                }
                MonitorItems = items;
                PointsReady = true;
            }
            catch (Exception ex)
            {
                if (version == loadVersion)
                    MessageBus.Current.SendMessage(new SnackBarMessage($"加载点表失败：{ex.Message}", 3));
            }
        }

        private void NormalizeEditingMonitorItem()
        {
            if (EditingMonitorItem.DataType == DataType.DataBlock && EditingMonitorItem.DB == 0)
                EditingMonitorItem.DB = SelectedConfig.DBNumber;
            EditingMonitorItem.Count = S7PlcExtension.GetPointLength(EditingMonitorItem);
        }

        private void OnLogRecived(string msg)
        {
            if (SendLog)
                MessageBus.Current.SendMessage(new SnackBarMessage(msg, 1));
        }

        private void UpdateConnectionState()
        {
            Connected = Monitoring && PointsReady && SelectedConfig != null && s7Service.IsConnectedTo(SelectedConfig.Id);
            if (SendLog)
                MessageBus.Current.SendMessage(new SnackBarMessage(Connected ? "PLC 已连接" : "PLC 已断开", 1));
        }
    }
}
