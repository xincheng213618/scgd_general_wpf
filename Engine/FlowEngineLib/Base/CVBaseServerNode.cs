using FlowEngineLib.Algorithm;
using FlowEngineLib.MQTT;
using FlowEngineLib.Node.Algorithm;
using FlowEngineLib.Runtime;
using log4net;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace FlowEngineLib.Base;

public class CVBaseServerNode : CVDeviceNode
{
	private sealed class IgnoreErrorsExecutionState
	{
		public int Started;
	}

	private static readonly ILog logger = LogManager.GetLogger(typeof(CVBaseServerNode));
	private static readonly AsyncLocal<(CVBaseServerNode Node, string SerialNumber, CVTransAction Transaction)?> completionRelease = new();

	private readonly ConditionalWeakTable<CVStartCFC, IgnoreErrorsExecutionState> ignoreErrorsExecutions = new();
	private readonly AsyncLocal<bool> usePublishedPreStep = new();

	protected string _Token;
	protected int _MaxTime;
	protected bool _ContinueOnFail;

	internal IFlowServiceResolver RuntimeServiceResolver { get; set; }
	internal RemoteFlowResultBinder RemoteResultBinderOverride { get; set; }

	protected STNodeOption m_op_svr_out_act;

	protected STNodeOption m_op_end;

	protected STNodeOption m_in_start;

	protected STNodeOption m_in_act_status;

	protected ConcurrentDictionary<string, CVTransAction> m_trans_action;

	protected bool m_is_out_release;

	protected string operatorCode;

	protected string _TempName;

	protected int _TempId;

	protected STNodeEditText<string> m_ctrl_temp;

	protected string _ImgFileName;

	protected bool m_has_svr_item;

	protected Rectangle m_custom_item;

	protected string m_in_text;

	protected CVServerResponse svrRecvResp;

	[System.ComponentModel.DataAnnotations.Display(Order = -200)]
    [System.ComponentModel.PropertyEditorTypeAttribute(typeof(FlowEngineLib.PropertyEditor.FlowDeviceNameEditor))]
    [STNodeProperty("设备代码", "设备代码", false, false)]
	public new string DeviceCode
	{
		get
		{
			return base.DeviceCode;
		}
		set
		{
			base.DeviceCode = value;
            OnPropertyChanged();
        }
    }

	public string Token
	{
		get
		{
			return _Token;
		}
		set
		{
			_Token = value;
            OnPropertyChanged();
        }
    }


	[STNodeProperty("允许失败继续", "服务返回Fail时按正常流程继续", true)]
	public bool ContinueOnFail
	{
		get
		{
			return _ContinueOnFail;
		}
		set
		{
			_ContinueOnFail = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("最大超时", "最大超时", false, false)]
	public int MaxTime
	{
		get
		{
			return _MaxTime;
		}
		set
		{
			_MaxTime = value;
			OnPropertyChanged();
		}
	}
    public string TempDisName => _TempName;

	public string DefaultPublishTopic => m_nodeType + "/CMD/" + m_nodeName;

	public string DefaultSubscribeTopic => m_nodeType + "/STATUS/" + m_nodeName;

	protected CVBaseServerNode(string title, string nodeType, string nodeName, string deviceCode)
		: base(title, nodeType, nodeName, deviceCode)
	{
		Init();
	}

	protected CVBaseServerNode(string title, string nodeType)
		: this(title, nodeType, "S01", "DEV01")
	{
	}

	private void Init()
	{
		m_in_text = "IN";
		operatorCode = "Finish";
		m_has_svr_item = false;
		m_is_out_release = true;
		_ContinueOnFail = false;
		_TempId = -1;
		_MaxTime = 5000;
		_TempName = "";
		_ImgFileName = string.Empty;
		base.AutoSize = false;
		base.Width = StandardNodeWidth;
		base.Height = 85;
		m_custom_item = new Rectangle(StandardNodeContentPadding, 30, StandardNodeContentWidth, 18);
	}




    public override string OnGetDrawTitle()
	{
        return $"{base.Title}";
	}

	protected override string GetCompactSummaryValue()
	{
		return TempDisName;
	}

	protected override void OnCreate()
	{
		base.OnCreate();
		m_in_start = base.InputOptions.Add(m_in_text, typeof(CVStartCFC), bSingle: true);
		m_op_end = base.OutputOptions.Add("OUT", typeof(CVStartCFC), bSingle: false);
		if (m_has_svr_item)
		{
			m_in_act_status = base.InputOptions.Add("IN_SVR_RESP", typeof(CVMQTTRequest), bSingle: true);
			m_op_svr_out_act = base.OutputOptions.Add("OUT_SVR", typeof(MQActionEvent), bSingle: false);
			m_in_act_status.Connected += m_in_op_Connected;
			m_in_act_status.DataTransfer += m_in_act_status_DataTransfer;
		}
		m_in_start.Connected += m_in_op_Connected;
		m_in_start.DataTransfer += m_in_start_DataTransfer;
		m_trans_action = new ConcurrentDictionary<string, CVTransAction>();
	}

	public STNodeEditText<string> CreateTempControl(Rectangle rect, string text = "模板:")
	{
		m_ctrl_temp = CreateStringControl(rect, text, TempDisName);
		return m_ctrl_temp;
	}

	public CVTemplateParam BuildTemp()
	{
		return new CVTemplateParam
		{
			ID = _TempId,
			Name = _TempName
		};
	}

	public CVTemplateParam BuildTemp(AlgorithmBaseParam param)
	{
		param.TemplateParam = BuildTemp();
		return param.TemplateParam;
	}

	public void BuildImageParam(string _ImgFileName, CVOLED_COLOR _Color, AlgorithmImageParam _param)
	{
		_param.Color = _Color;
		if (!string.IsNullOrEmpty(_ImgFileName))
		{
			_param.ImgFileName = _ImgFileName;
			_param.FileType = GetImageFileType(_ImgFileName);
		}
		BuildTemp(_param);
	}

    public void BuildImageParam(string _ImgFileName, CVOLED_Channel channel, AlgorithmImageParam _param)
    {
        _param.Channel = channel;
        if (!string.IsNullOrEmpty(_ImgFileName))
        {
            _param.ImgFileName = _ImgFileName;
            _param.FileType = GetImageFileType(_ImgFileName);
        }
        BuildTemp(_param);
    }

    public void BuildImageParam(string _ImgFileName, AlgorithmImageParam _param)
    {
        BuildImageParam(_ImgFileName, CVOLED_COLOR.GREEN, _param);
    }

    public void BuildImageParam(AlgorithmImageParam _param)
    {
        BuildImageParam(_ImgFileName, CVOLED_COLOR.GREEN, _param);
    }

    public void BuildImageParam(CVOLED_COLOR _Color, AlgorithmImageParam _param)
    {
        BuildImageParam(_ImgFileName, _Color, _param);
    }

    public void BuildImageParam(CVOLED_Channel channel, AlgorithmImageParam _param)
    {
        BuildImageParam(_ImgFileName, channel, _param);
    }


	protected void setTempName(string name)
	{
		_TempName = name;
		if (m_ctrl_temp != null)
		{
			m_ctrl_temp.Value = TempDisName;
		}
	}

    private async Task WaitingOverTimeAsync(CVBaseEventCmd cmd)
    {
		CVMQTTRequest cmd2 = cmd.cmd;
		int maxDelay = GetMaxDelay();

        // 使用异步等待，避免线程池阻塞
        logger.DebugFormat("[{0}] WaitForMessageAsync", ToShortString());
        bool result = await cmd.waiter.WaitForMessageAsync(maxDelay);
		if (logger.IsInfoEnabled)
		{
            if (result)
                logger.DebugFormat("[{0}]Task.Completed successfully", ToShortString());
            else
                logger.InfoFormat("[{0}]Task.Timed out after {1}ms", ToShortString(), maxDelay);
		}
		if (result)
		{
			return;
		}
		if (!m_trans_action.TryGetValue(
				cmd2.SerialNumber,
				out CVTransAction trans)
			|| !trans.TryTakeActionCommand(
				cmd2.MsgID,
				out CVBaseEventCmd claimedCommand))
		{
			return;
		}

		if (m_trans_action.TryRemove(
				new KeyValuePair<string, CVTransAction>(
					cmd2.SerialNumber,
					trans)))
		{
			if (logger.IsInfoEnabled)
			{
				logger.InfoFormat("[{0}]OverTime => {1} ms", ToShortString(), maxDelay);
			}
			CompleteRuntimeFailure(
				trans,
				claimedCommand,
				FlowFailureKind.Timeout,
				$"OverTime {maxDelay}ms",
				-2);
		}
		else
		{
			logger.DebugFormat(
				"[{0}]Timeout lost completion ownership => {1}/{2}",
				ToShortString(),
				cmd2.SerialNumber,
				cmd2.MsgID);
		}
    }

	protected virtual int GetMaxDelay()
	{
		return _MaxTime;
	}

	protected virtual void Reset(CVTransAction trans)
	{
		if (trans != null)
		{
			Reset(trans.trans_action);
		}
	}

	private string GetFullNodeName()
	{
		return base.Title + "." + m_nodeName;
	}

	protected string GetServiceName()
	{
		return m_nodeName;
	}

	protected string GetDeviceCode()
	{
		return base.DeviceCode;
	}

	public string GetSendTopic()
	{
		string result = DefaultPublishTopic;
		MQTTServiceInfo service = GetRuntimeService();
		if (service != null)
		{
			result = service.PublishTopic;
		}
		return result;
	}

	public string GetRecvTopic()
	{
		string result = DefaultSubscribeTopic;
		MQTTServiceInfo service = GetRuntimeService();
		if (service != null)
		{
			result = service.SubscribeTopic;
		}
		return result;
	}

	protected string GetToken()
	{
		return Token;
	}

	protected virtual void m_in_op_Connected(object sender, STNodeOptionEventArgs e)
	{
		STNode owner = e.TargetOption.Owner;
		string eventName = "";
		if (sender == m_in_start)
		{
			eventName = "Start";
		}
		else if (sender == m_in_act_status)
		{
			eventName = operatorCode;
		}
		#pragma warning disable CS0618
		if (e.TargetOption.Owner.GetType() == typeof(MQTTSubscribeHub))
		{
			((MQTTSubscribeHub)owner).SetEventInfo(e.TargetOption, eventName, GetRecvTopic(), m_nodeName, m_deviceCode);
		}
		#pragma warning restore CS0618
	}

	protected void DoTransferToServer(CVStartCFC action, STNodeOptionEventArgs e)
	{
		if (action.IsRunning)
		{
			// A branch owns its request and response data; sibling branches retain the upstream result.
			action = new CVStartCFC(action);
			var source = new STNodeOption(e.TargetOption.Text, typeof(CVStartCFC), false) { Data = action };
			e = new STNodeOptionEventArgs(e.IsSponsor, source, e.Status);
		}
		CVTransAction cVTransAction = GetOrAdmitTransaction(action);
		if (cVTransAction != null && !cVTransAction.IsCanceled && (!action.IsRunning || !IsRetiredRun(action)))
		{
			CVMQTTRequest actionEvent = getActionEvent(e);
			if (actionEvent != null)
			{
				CVBaseEventCmd cmd = AddActionCmd(cVTransAction, actionEvent);
				if (cmd == null)
				{
					return;
				}
				string message = JsonConvert.SerializeObject(actionEvent, Formatting.None);
				string token = GetToken();
				MQActionEvent act = new MQActionEvent(NodeID, actionEvent.MsgID, m_nodeName, GetDeviceCode(), GetSendTopic(), actionEvent.EventName, message, token);
				DoTransferToServer(cVTransAction, act, cmd);
			}
			else
			{
				cVTransAction.NodeFailed("Build MQTT Request failed", GetFullNodeName(), NodeID);
			}
		}
	}

	private CVTransAction GetOrAdmitTransaction(CVStartCFC action)
	{
		string serialNumber = action.SerialNumber;
		CVTransAction candidate = null;
		while (!action.IsRunning || !IsRetiredRun(action))
		{
			m_trans_action.TryGetValue(serialNumber, out CVTransAction current);
			if (current != null && OwnsRun(current, action))
			{
				current.trans_action = action;
				return current;
			}
			if (!action.IsRunning && (!_ignoreErrors || current != null)) return null;
			if (current != null && !IsRetiredRun(current.trans_action)) return null;

			candidate ??= new CVTransAction(action);
			if (current == null)
			{
				if (m_trans_action.TryAdd(serialNumber, candidate)) return candidate;
			}
			else if (m_trans_action.TryUpdate(serialNumber, candidate, current))
			{
				CancelStoppedTransaction(current);
				return candidate;
			}
		}
		return null;
	}

	private static bool IsRetiredRun(CVStartCFC action) => action.HasFinished || action.RuntimeResources.IsDisposed;

	private static bool OwnsRun(CVTransAction transaction, CVStartCFC action) =>
		ReferenceEquals(transaction.trans_action.RuntimeResources, action.RuntimeResources);

	protected void DoTransferToServer(
		CVTransAction trans,
		MQActionEvent act,
		CVBaseEventCmd cmd,
		bool publishNodeRun = true)
	{
		svrRecvResp = null;
		FlowLocalExecution localExecution = null;
		Exception localSelectionError = null;
		try { localExecution = CreateLocalExecution(cmd.cmd); }
		catch (Exception ex) { localSelectionError = ex; }
		if (localExecution != null || localSelectionError != null)
		{
			if (publishNodeRun) PublishNodeRun(CreateNodeRunEventArgs(trans, act));
			trans.ResetStartTime();
			if (localExecution == null || localExecution.UseNodeTimeout)
				ObserveBackgroundTask(WaitingOverTimeAsync(cmd), "local timeout monitor");
			ObserveBackgroundTask(ExecuteLocalAsync(trans, cmd, localExecution, localSelectionError), "local execution");
			return;
		}
		if (publishNodeRun)
		{
			PublishNodeRun(CreateNodeRunEventArgs(trans, act));
		}
		if (m_in_act_status == null || m_in_act_status.ConnectionCount == 0)
		{
			cmd.ReplyTopic = GetRecvTopic();
			trans.trans_action.GetStartNode().DoSubscribe(cmd.ReplyTopic, this);
		}
		trans.ResetStartTime();
		if (m_op_svr_out_act != null && m_op_svr_out_act.ConnectionCount > 0)
		{
			act.Topic = GetRecvTopic();
			m_op_svr_out_act.TransferData(act);
		}
		else
		{
			DispatchRemoteCommand(trans, act, cmd);
		}

		// Waiter is already asynchronous; keeping the task directly avoids
		// an extra thread-pool hop while the command itself remains the
		// single completion token shared by response and timeout paths.
		ObserveBackgroundTask(
			WaitingOverTimeAsync(cmd),
			"timeout monitor");
	}

    [Browsable(false), JsonIgnore]
    public virtual bool RequiresRemoteService => !(FlowLocalExecution.CanExecuteLocally?.Invoke(this) ?? false);

	protected virtual FlowLocalExecution CreateLocalExecution(CVMQTTRequest request) => FlowLocalExecution.CreateForNode?.Invoke(this, request);

	protected virtual void DispatchRemoteCommand(CVTransAction trans, MQActionEvent action, CVBaseEventCmd command)
	{
		var start = trans.trans_action.GetStartNode();
		RemoteFlowResultTracking.TrackRegistered(trans.trans_action, start, action, command, RemoteResultBinderOverride);
		start.DoPublish(action);
	}

	protected virtual void ExecuteLocalCommand(CVTransAction trans, FlowLocalExecution execution) => execution.Execute();

	private async Task ExecuteLocalAsync(CVTransAction trans, CVBaseEventCmd cmd, FlowLocalExecution execution, Exception failure)
	{
		using (execution)
		{
			if (trans.IsCanceled || trans.trans_action.RuntimeResources.IsDisposed) return;
			try
			{
				if (failure == null)
				{
					execution.Bind(trans.trans_action);
					await Task.Run(() => ExecuteLocalCommand(trans, execution)).ConfigureAwait(false);
				}
			}
			catch (Exception ex) { failure = ex; }
			CVMQTTRequest request = cmd.cmd;
			DoServerStatusRecv(new CVBaseDataFlowResp
			{
				MsgID = request.MsgID, SerialNumber = request.SerialNumber,
				ServiceName = request.ServiceCode, DeviceNodeCode = request.DeviceNodeCode,
				EventName = request.EventName, ZIndex = request.ZIndex,
				Code = failure == null ? 0 : -1, Message = failure?.Message ?? "ok",
				Data = failure == null ? execution : null
			});
		}
	}

	private FlowEngineNodeRunEventArgs CreateNodeRunEventArgs(
		CVTransAction trans,
		MQActionEvent action)
	{
		return new FlowEngineNodeRunEventArgs
		{
			SerialNumber = trans.trans_action.SerialNumber,
			SendTopic = action.Topic,
			SendMsgId = action.MsgID,
			SendEventName = action.EventName,
			SendPayload = action.Message
		};
	}

	protected void PublishNodeRun(FlowEngineNodeRunEventArgs args)
	{
		Delegate[] handlers =
			base.nodeRunEvent?.GetInvocationList()
			?? Array.Empty<Delegate>();
		foreach (FlowEngineNodeRunEvent handler in
			handlers.Cast<FlowEngineNodeRunEvent>())
		{
			try
			{
				handler(this, args);
			}
			catch (Exception ex)
			{
				logger.Error(
					$"[{ToShortString()}] node-run subscriber failed",
					ex);
			}
		}
	}

	protected void PublishNodeEnd(FlowEngineNodeEndEventArgs args)
	{
		Delegate[] handlers =
			base.nodeEndEvent?.GetInvocationList()
			?? Array.Empty<Delegate>();
		foreach (FlowEngineNodeEndEvent handler in
			handlers.Cast<FlowEngineNodeEndEvent>())
		{
			try
			{
				handler(this, args);
			}
			catch (Exception ex)
			{
				logger.Error(
					$"[{ToShortString()}] node-end subscriber failed",
					ex);
			}
		}
	}

	public bool DoServerStatusRecv(CVBaseDataFlowResp statusEvent)
	{
		if (!IsThisNode(statusEvent))
		{
			return false;
		}
		string eventName = statusEvent.EventName;
		string serialNumber = statusEvent.SerialNumber;
		if (string.IsNullOrEmpty(eventName) || eventName.Equals("Heartbeat"))
		{
			logger.WarnFormat("[{0}]EventName is Heartbeat or empty => {1}", ToShortString(), eventName);
			return false;
		}
		if (logger.IsDebugEnabled)
		{
			logger.DebugFormat("[{0}] {1} => {2}", ToShortString(), eventName, serialNumber);
		}
		CVTransAction cVTransByEvent = GetCVTransByEvent(serialNumber, eventName);
		if (cVTransByEvent != null)
		{
			if (string.IsNullOrEmpty(statusEvent.MsgID)
				|| !cVTransByEvent.TryGetActionCommand(statusEvent.MsgID, out CVBaseEventCmd pendingCommand)
				|| pendingCommand.RemoteResult?.CanAccept(statusEvent) == false)
				return false;
			CVServerResponse cVServerResponse = BuildServerResponse(cVTransByEvent, statusEvent);
			cVServerResponse.HasExplicitCode = statusEvent.HasExplicitCode;
			if (cVServerResponse.Status != ActionStatusEnum.Pending
				&& cVTransByEvent.TryTakeActionCommand(
					cVServerResponse.Id,
					out CVBaseEventCmd cVBaseEventCmd))
			{
				cVBaseEventCmd.resp = cVServerResponse;
				cVBaseEventCmd.waiter.SignalMessageReceived();
				if (TryCancelClaimedResponse(cVTransByEvent, cVBaseEventCmd)) return true;
				try
				{
					if (cVServerResponse.Data is FlowLocalExecution localExecution)
					{
						cVServerResponse.Data = localExecution.Complete(cVTransByEvent.trans_action);
						if (TryCancelClaimedResponse(cVTransByEvent, cVBaseEventCmd)) return true;
					}
					OnServerResponse(
						cVServerResponse,
						cVTransByEvent.trans_action);
					if (TryCancelClaimedResponse(cVTransByEvent, cVBaseEventCmd)) return true;
					RemoteFlowResultTracking.Complete(cVTransByEvent.trans_action, cVBaseEventCmd, cVServerResponse);
				}
				catch (Exception ex)
				{
					if (TryCancelClaimedResponse(cVTransByEvent, cVBaseEventCmd)) return true;
					logger.Error(
						$"[{ToShortString()}] response handling failed",
						ex);
					if (m_trans_action.TryRemove(
							new KeyValuePair<string, CVTransAction>(
								cVTransByEvent.trans_action.SerialNumber,
								cVTransByEvent)))
					{
						CompleteRuntimeFailure(
							cVTransByEvent,
							cVBaseEventCmd,
							FlowFailureKind.Technical,
							ex.Message,
							-3);
					}
					return true;
				}

				if (TryCancelClaimedResponse(cVTransByEvent, cVBaseEventCmd)) return true;
				if (IsCacheActResponse(
						cVTransByEvent,
						cVServerResponse))
				{
					if (!cVTransByEvent.trans_action.IsPaused
						|| !cVTransByEvent.TryAddActionCommand(cVServerResponse.Id, cVBaseEventCmd))
					{
						PublishCanceledAttempt(
							cVTransByEvent,
							cVBaseEventCmd,
							"Flow stopped while the response was cached.");
					}
					return true;
				}

				DoThisNodeCompleted(cVTransByEvent, cVBaseEventCmd);
				return true;
			}
		}
		else
		{
			logger.WarnFormat("[{0}] => {1}", ToShortString(), JsonConvert.SerializeObject(statusEvent));
		}
		return false;
	}

	private bool IsThisNode(CVBaseDataFlowResp statusEvent)
	{
		if (!string.IsNullOrEmpty(statusEvent.DeviceNodeCode))
		{
			return statusEvent.DeviceNodeCode == NodeID;
		}
		if (statusEvent.ZIndex == base.ZIndex && statusEvent.EventName == operatorCode)
		{
			return true;
		}
		return false;
	}

	protected virtual void OnServerResponse(CVServerResponse resp, CVStartCFC startCFC)
	{
		svrRecvResp = resp;
	}

	private void m_in_act_status_DataTransfer(object sender, STNodeOptionEventArgs e)
	{
		if (HasData(e))
		{
			if (logger.IsDebugEnabled)
			{
				logger.DebugFormat("[{0}] recv status => {1}", ToShortString(), JsonConvert.SerializeObject(e.Data));
			}
			DoServerStatusRecv(e.Data as CVBaseDataFlowResp);
		}
	}

	private CVTransAction GetCVTransByEvent(string serialNumber, string eventName)
	{
		if (!string.IsNullOrEmpty(serialNumber) && m_trans_action.TryGetValue(serialNumber, out var result))
		{
			if (string.IsNullOrEmpty(eventName))
			{
				return result;
			}
			if (eventName.Equals(operatorCode))
			{
				return result;
			}
		}
		return null;
	}

	private CVServerResponse BuildServerResponse(CVTransAction trans, CVBaseDataFlowResp statusEvent)
	{
		CVServerResponse cVServerResponse = null;
		if (statusEvent.Code == 0)
		{
			return new CVServerResponse(statusEvent.MsgID, ActionStatusEnum.Finish, statusEvent.Message, statusEvent.EventName, statusEvent.Data);
		}
		if (statusEvent.Code == 102)
		{
			return new CVServerResponse(statusEvent.MsgID, ActionStatusEnum.Pending, statusEvent.Message, statusEvent.EventName, statusEvent.Data);
		}
		return new CVServerResponse(statusEvent.MsgID, ActionStatusEnum.Failed, statusEvent.Message, statusEvent.EventName, statusEvent.Data);
	}

	protected virtual void m_in_start_DataTransfer(object sender, STNodeOptionEventArgs e)
	{
		if (e.Status != ConnectionStatus.Connected)
		{
			return;
		}
		if (HasData(e))
		{
			if (e.Data is CVStartCFC { SerialNumber: var serialNumber } cVStartCFC)
			{
				CVTransAction cVTransByEvent = GetCVTransByEvent(serialNumber, string.Empty);
				if (logger.IsDebugEnabled)
				{
					logger.DebugFormat("[{0}]DoServerTransfer => {1}", ToShortString(), cVStartCFC.ToShortString());
				}
				cVStartCFC.NormalizeStopStatus();
				if (cVStartCFC.IsRunning && IsRetiredRun(cVStartCFC)) return;
				if (cVTransByEvent != null && !OwnsRun(cVTransByEvent, cVStartCFC))
				{
					if (cVStartCFC.FlowStatus == StatusTypeEnum.Completed || ShouldEndFlowImmediately(cVStartCFC))
						m_op_end.TransferData(cVStartCFC);
					// A retry can reach this node before the retired run's stop is forwarded.
					if (!cVStartCFC.IsRunning || !IsRetiredRun(cVTransByEvent.trans_action)) return;
					cVTransByEvent = null;
				}
				if (cVStartCFC.FlowStatus == StatusTypeEnum.Completed)
				{
					DoTransCompleted(cVTransByEvent, cVStartCFC);
					return;
				}
				bool isIgnoredErrorExecution = false;
				if (_ignoreErrors && cVStartCFC.FlowStatus != StatusTypeEnum.Runing)
				{
					if (!TryStartIgnoredErrorExecution(cVStartCFC))
					{
						return;
					}
					isIgnoredErrorExecution = true;
				}
				if (!isIgnoredErrorExecution && ShouldEndFlowImmediately(cVStartCFC))
				{
					if (cVTransByEvent != null)
					{
						if (RemoveTransaction(cVTransByEvent)) CancelStoppedTransaction(cVTransByEvent);
					}
					else if (!m_trans_action.ContainsKey(serialNumber))
					{
						Reset(cVStartCFC);
					}
					FinishFlow(cVStartCFC);
					m_op_end.TransferData(e.Data);
					return;
				}
				if (isIgnoredErrorExecution || cVStartCFC.FlowStatus == StatusTypeEnum.Runing)
				{
					if (cVTransByEvent != null)
					{
						cVTransByEvent.ResetStartTime();
						if (cVTransByEvent.trans_action.FlowStatus == StatusTypeEnum.Paused)
						{
							foreach (CVBaseEventCmd value in
								cVTransByEvent.GetActionCommandsSnapshot())
							{
								if (value.cmd.SerialNumber.Equals(serialNumber))
								{
									DoTransNodeEndOut(cVTransByEvent, value);
									break;
								}
							}
							return;
						}
						if (cVTransByEvent.trans_action.FlowStatus != StatusTypeEnum.Runing)
						{
							DoTransferToServer(cVStartCFC, e);
						}
					}
					else
					{
						DoTransferToServer(cVStartCFC, e);
					}
					return;
				}
				if (cVTransByEvent != null)
				{
					if (logger.IsDebugEnabled)
					{
						logger.DebugFormat("[{0}]DoServerTransfer Cancel.", ToShortString());
					}
					cVTransByEvent.Cancel();
					Reset(cVTransByEvent);
				}
				else
				{
					Reset(cVStartCFC);
				}
				m_op_end.TransferData(e.Data);
			}
			else
			{
				logger.WarnFormat("TargetData Type is not flow common type => {0}", e.TargetOption.DataType.AssemblyQualifiedName);
			}
		}
		else
		{
			m_op_end.TransferData(e.Data);
			if (m_op_svr_out_act != null)
			{
				m_op_svr_out_act.TransferData(null);
			}
		}
	}

	protected virtual void Reset(CVStartCFC action)
	{
	}

	private bool RemoveTransaction(CVTransAction transaction) =>
		m_trans_action.TryRemove(new KeyValuePair<string, CVTransAction>(transaction.trans_action.SerialNumber, transaction));

	private void CancelStoppedTransaction(CVTransAction transaction)
	{
		transaction.Cancel();
		CompleteCanceledPendingAttempts(transaction, "Flow stopped before the node attempt completed.");
		Reset(transaction);
	}

	protected CVBaseEventCmd AddActionCmd(
		CVTransAction trans,
		CVMQTTRequest sendEvent)
	{
		if (logger.IsDebugEnabled)
		{
			logger.DebugFormat("Add To Server request => {0}", JsonConvert.SerializeObject(sendEvent));
		}
		return trans.TryStartActionCommand(
				sendEvent,
				_ignoreErrors,
				out CVBaseEventCmd command)
			? command
			: null;
	}

	protected bool HasTransAction(string serialNumber, ref CVTransAction trans)
	{
		if (m_trans_action.TryGetValue(serialNumber, out var found))
		{
			trans = found;
			return true;
		}
		return false;
	}

	protected virtual void DoTransCompleted(CVTransAction trans, CVStartCFC action)
	{
		logger.DebugFormat("[{0}]DoTransCompleted => {1}", ToShortString(), action.SerialNumber);
		// Keep the legacy override bound to this transaction, including deferred calls to its base method.
		var previousRelease = completionRelease.Value;
		completionRelease.Value = (this, action.SerialNumber, trans);
		try { release(action.SerialNumber); }
		finally { completionRelease.Value = previousRelease; }
		m_op_end.TransferData(action);
	}

	private bool ShouldContinueOnFailedResponse(CVServerResponse resp)
	{
		return ContinueOnFail && resp.Status == ActionStatusEnum.Failed;
	}

	private void DoIgnoredFailedResponse(CVTransAction trans, CVServerResponse resp)
	{
		string nodeName = GetFullNodeName();
		trans.trans_action.SetStatusType(StatusTypeEnum.Runing);
		AddIgnoredFailedNode(trans.trans_action, resp, nodeName);
		if (resp.Data != null)
		{
			trans.NodeFinished(base.NodeType, resp.Data);
		}
		logger.WarnFormat("[{0}]CVTransAction Failed ignored by ContinueOnFail => {1}", ToShortString(), JsonConvert.SerializeObject(trans.trans_action));
	}

	private static void AddIgnoredFailedNode(CVStartCFC action, CVServerResponse resp, string nodeName)
	{
		const string key = "IgnoredFailedNodes";
		Dictionary<string, object> item = new Dictionary<string, object>
		{
			["NodeName"] = nodeName,
			["Message"] = resp.Message ?? string.Empty,
			["EventName"] = resp.EventName ?? string.Empty,
			["MsgID"] = resp.Id ?? string.Empty,
			["Time"] = DateTime.Now.ToString("O")
		};
		if (action.Data.TryGetValue(key, out object value) && value is List<Dictionary<string, object>> list)
		{
			list.Add(item);
		}
		else
		{
			action.Data[key] = new List<Dictionary<string, object>> { item };
		}
	}

	private bool DoTransNodeEndOut(CVTransAction trans, CVBaseEventCmd cmd)
	{
		using IDisposable finishedNotificationDeferral = trans.trans_action.DeferFlowCompletionNotification();
		if (TryCancelClaimedResponse(trans, cmd)) return false;
		CVServerResponse resp = cmd.resp;
		bool isIgnoredFailed = ShouldContinueOnFailedResponse(resp);
		string statusMessage = resp.Message ?? string.Empty;
		if (resp.Status == ActionStatusEnum.Finish)
		{
			dynamic data = resp.Data;
			if (data != null)
			{
				trans.NodeFinished(base.NodeType, data);
			}
		}
		else if (isIgnoredFailed)
		{
			DoIgnoredFailedResponse(trans, resp);
		}
		else if (resp.Status == ActionStatusEnum.Failed)
		{
			trans.NodeFailed(statusMessage, GetFullNodeName(), NodeID);
			logger.WarnFormat("[{0}]CVTransAction Failed => SerialNumber={1}, NodeId={2}, Message={3}", ToShortString(), trans.trans_action.SerialNumber, NodeID, statusMessage);
		}

		if (resp.Status != ActionStatusEnum.Failed)
		{
			trans.AddTTL();
		}
        TimeSpan timeSpan = DateTime.Now - trans.startTime;
		if (logger.IsDebugEnabled)
		{
			logger.DebugFormat("[{0}]Node completed. Transfer to the next node. TotalTime={1}/{2}", ToShortString(), timeSpan.ToString(), trans.startTime.ToString("O"));
		}
		m_op_end.TransferData(trans.trans_action);
		PublishNodeEnd(new FlowEngineNodeEndEventArgs
		{
			SerialNumber = trans.trans_action.SerialNumber,
			RecvTopic = GetRecvTopic(),
			RecvMsgId = cmd.cmd?.MsgID,
			RecvEventName = cmd.resp?.EventName,
			RecvStatusCode = cmd.resp?.Status == ActionStatusEnum.Finish || isIgnoredFailed ? 0 : (cmd.resp?.Status == ActionStatusEnum.Failed ? -1 : null),
			RecvStatusMessage = isIgnoredFailed
				? $"Ignored Failed: {cmd.resp?.Message}"
				: statusMessage,
			RecvPayload = cmd.resp?.Data != null ? JsonConvert.SerializeObject(cmd.resp.Data) : null,
			FailureKind = resp.Status == ActionStatusEnum.Failed
				? FlowFailureKind.Business
				: null
		});
		return true;
	}

	private void CompleteRuntimeFailure(
		CVTransAction trans,
		CVBaseEventCmd command,
		FlowFailureKind failureKind,
		string failureMessage,
		int statusCode)
	{
		if (trans == null || command?.cmd == null)
		{
			return;
		}
		using IDisposable finishedNotificationDeferral = trans.trans_action.DeferFlowCompletionNotification();
		string statusMessage = failureMessage ?? string.Empty;
		if (failureKind == FlowFailureKind.Timeout)
		{
			trans.NodeOverTime(GetFullNodeName(), NodeID);
		}
		else
		{
			trans.NodeFailed(statusMessage, GetFullNodeName(), NodeID);
		}

		Reset(trans);
		m_op_end.TransferData(trans.trans_action);
		PublishNodeEnd(new FlowEngineNodeEndEventArgs
		{
			SerialNumber = trans.trans_action.SerialNumber,
			RecvTopic = GetRecvTopic(),
			RecvMsgId = command.cmd.MsgID,
			RecvEventName = command.resp?.EventName
				?? command.cmd.EventName,
			RecvStatusCode = statusCode,
			RecvStatusMessage = statusMessage,
			RecvPayload = command.resp?.Data != null
				? JsonConvert.SerializeObject(command.resp.Data)
				: null,
			FailureKind = failureKind
		});
	}

	private void ObserveBackgroundTask(
		Task task,
		string operation)
	{
		_ = task.ContinueWith(
			faultedTask => logger.Error(
				$"[{ToShortString()}] {operation} task failed",
				faultedTask.Exception),
			CancellationToken.None,
			TaskContinuationOptions.OnlyOnFaulted
				| TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default);
	}

	private void CompleteCanceledPendingAttempts(
		CVTransAction trans,
		string message)
	{
		foreach (var item in
			trans.GetActionCommandPairsSnapshot())
		{
			if (!trans.TryTakeActionCommand(
					item.Key,
					out CVBaseEventCmd command))
			{
				continue;
			}

			command.waiter.SignalMessageReceived();
			PublishCanceledAttempt(trans, command, message);
		}
	}

	private void PublishCanceledAttempt(
		CVTransAction trans,
		CVBaseEventCmd command,
		string message)
	{
		PublishNodeEnd(new FlowEngineNodeEndEventArgs
		{
			SerialNumber = trans.trans_action.SerialNumber,
			RecvTopic = GetRecvTopic(),
			RecvMsgId = command.cmd?.MsgID,
			RecvEventName = command.cmd?.EventName,
			RecvStatusCode = -4,
			RecvStatusMessage = message,
			FailureKind = FlowFailureKind.Canceled
		});
	}

	private bool TryCancelClaimedResponse(CVTransAction trans, CVBaseEventCmd command)
	{
		if (!trans.IsCanceled && (command.AllowTerminalCleanup || !IsRetiredRun(trans.trans_action))) return false;
		command.RemoteResult = null;
		PublishCanceledAttempt(trans, command, "Flow stopped before the node response was delivered.");
		return true;
	}

	protected virtual void release(string serialNumber)
	{
		if (completionRelease.Value is { } completion && ReferenceEquals(completion.Node, this)
			&& string.Equals(completion.SerialNumber, serialNumber, StringComparison.Ordinal))
		{
			CVTransAction transaction = completion.Transaction;
			if (transaction != null ? RemoveTransaction(transaction) : !m_trans_action.ContainsKey(serialNumber))
				ResetReleasedTransaction(transaction);
			return;
		}

		m_trans_action.TryRemove(serialNumber, out var cVTransAction);
		ResetReleasedTransaction(cVTransAction);
	}

	private void ResetReleasedTransaction(CVTransAction transaction)
	{
		if (transaction != null)
		{
			if (logger.IsDebugEnabled)
			{
				logger.DebugFormat("{0} release => {1}", ToShortString(), transaction.trans_action.SerialNumber);
			}
		}
		if (m_op_svr_out_act != null)
		{
			m_op_svr_out_act.TransferData(null);
		}
		Reset(transaction);
	}

	protected virtual CVMQTTRequest getActionEvent(STNodeOptionEventArgs e)
	{
		CVMQTTRequest result = null;
		CVStartCFC cVStartCFC = (CVStartCFC)e.Data;
		CVBaseEventObj baseEvent = getBaseEvent(cVStartCFC);
		if (baseEvent != null)
		{
			result = new CVMQTTRequest(GetServiceName(), GetDeviceCode(), baseEvent.EventName, cVStartCFC.SerialNumber, baseEvent.Data, GetToken(), base.ZIndex);
			result.DeviceNodeCode = NodeID;
		}
		return result;
	}

	protected CVBaseServerNode GetInputOpOwnerSvrNode(int idx)
	{
		if (idx < 0 || idx >= base.InputOptions.Count)
		{
			logger.ErrorFormat("[{0}]Input count less input index => {1} < {2}", ToShortString(), base.InputOptions.Count, idx);
			return null;
		}
		STNodeOption sTNodeOption = base.InputOptions[idx];
		CVBaseServerNode result = null;
		if (sTNodeOption.ConnectionCount == 1)
		{
			STNodeOption sTNodeOption2 = sTNodeOption.ConnectedOption.First();
			if (sTNodeOption2.Owner.GetType().IsSubclassOf(typeof(CVBaseServerNode)))
			{
				result = sTNodeOption2.Owner as CVBaseServerNode;
			}
		}
		else
		{
			logger.ErrorFormat("[{0}]Input[{1}] is disconnected", ToShortString(), idx);
		}
		return result;
	}

	protected virtual CVBaseEventObj getBaseEvent(CVStartCFC start)
	{
		CVBaseEventObj cVBaseEventObj = new CVBaseEventObj();
		if (start.Data.ContainsKey("Image"))
		{
			start.Data.Remove("Image");
		}
		cVBaseEventObj.Data = getBaseEventData(start);
		cVBaseEventObj.EventName = operatorCode;
		return cVBaseEventObj;
	}

	protected virtual object getBaseEventData(CVStartCFC start)
	{
		return new CommonEventData(start.SerialNumber, "");
	}

	private bool IsCacheActResponse(CVTransAction trans, CVServerResponse status)
	{
		return trans.trans_action.FlowStatus == StatusTypeEnum.Paused;
	}

	private static bool ShouldEndFlowImmediately(CVStartCFC start)
	{
		return start.TryGetStopStatus(out _);
	}

	private bool TryStartIgnoredErrorExecution(CVStartCFC start)
	{
		IgnoreErrorsExecutionState state = ignoreErrorsExecutions.GetValue(
			start,
			static _ => new IgnoreErrorsExecutionState());
		return Interlocked.Exchange(ref state.Started, 1) == 0;
	}

	private static void FinishFlow(CVStartCFC start)
	{
		if (start.TryDoFinishing())
		{
			start.FireFinished();
		}
	}

	protected void RemoveActionCmd(CVTransAction trans, string key)
	{
		trans.TryTakeActionCommand(key, out _);
	}

	private void DoThisNodeCompleted(CVTransAction trans, CVBaseEventCmd cmd)
	{
		CVServerResponse resp = cmd.resp;
		if (m_is_out_release)
		{
			logger.DebugFormat("[{0}]Remove request => {1}/{2}", ToShortString(), trans.trans_action.SerialNumber, cmd.cmd.MsgID);
			RemoveTransaction(trans);
		}
		else
		{
			RemoveActionCmd(trans, resp.Id);
		}
		Task.Run(delegate
		{
			DoNodeCompleted(trans, cmd);
		});
	}

	private void DoNodeCompleted(CVTransAction trans, CVBaseEventCmd cmd)
	{
		bool clearServerOutput = true;
		try
		{
			clearServerOutput = DoTransNodeEndOut(trans, cmd);
		}
		catch (Exception ex)
		{
			logger.ErrorFormat("[{0}]DoNodeCompleted transfer failed => {1}", ToShortString(), ex);
		}
		finally
		{
			if (clearServerOutput && m_op_svr_out_act != null)
			{
				try
				{
					m_op_svr_out_act.TransferData(null);
				}
				catch (Exception ex)
				{
					logger.ErrorFormat("[{0}]DoNodeCompleted clear server output failed => {1}", ToShortString(), ex);
				}
			}
		}
	}

	protected string GetTokenHide()
	{
		string result = string.Empty;
		MQTTServiceInfo service = GetRuntimeService();
		if (service != null)
		{
			result = service.Token;
		}
		return result;
	}

	private MQTTServiceInfo GetRuntimeService()
	{
		IFlowServiceResolver serviceResolver =
			RuntimeServiceResolver
			?? FlowRuntimeServiceResolver.Ambient;
		return serviceResolver != null
			? serviceResolver.GetService(m_nodeType, m_nodeName)
			: FlowServiceManager.Instance.GetService(m_nodeType, m_nodeName);
	}

	protected bool GetRecvMasterResult(AlgorithmPreStepParam param)
	{
		if (param == null || svrRecvResp?.Data == null)
		{
			return false;
		}

		if (!MasterResultDataHelper.TryRead(svrRecvResp.Data, base.NodeType, out string masterValue, out int masterId, out int masterResultType))
		{
			return false;
		}

		param.MasterValue = masterValue;
		param.MasterId = masterId;
		param.MasterResultType = masterResultType;
		return true;
	}

	protected virtual bool getPreStepParam(int idx, AlgorithmPreStepParam param)
	{
		if (usePublishedPreStep.Value) return false;
		CVBaseServerNode inputOpOwnerSvrNode = GetInputOpOwnerSvrNode(idx);
		if (inputOpOwnerSvrNode != null)
		{
			return inputOpOwnerSvrNode.GetRecvMasterResult(param);
		}
		return false;
	}

	protected void getPreStepParam(CVStartCFC start, AlgorithmPreStepParam param)
	{
		if (start.Data.ContainsKey("MasterId") || start.Data.ContainsKey("MasterResultType") || start.Data.ContainsKey("MasterValue"))
		{
			_getPreStepParam(start, param);
			return;
		}

		// Keep custom providers for empty packets without falling back to an unrelated node response.
		bool previous = usePublishedPreStep.Value;
		try
		{
			usePublishedPreStep.Value = true;
			if (!getPreStepParam(0, param)) _getPreStepParam(start, param);
		}
		finally
		{
			usePublishedPreStep.Value = previous;
		}
	}

	protected void _getPreStepParam(CVStartCFC start, AlgorithmPreStepParam param)
	{
		int value = -1;
		int masterResultType = -1;
		string key = "MasterResultType";
		string value2 = string.Empty;
		if (start.GetDataValueString(key, ref value2))
		{
			masterResultType = Convert.ToInt32(value2);
		}
		key = "MasterId";
		start.GetDataValueInt(key, ref value);
		string masterValue = null;
		start.GetDataValueString("MasterValue", ref masterValue);
		param.MasterValue = masterValue;
		param.MasterId = value;
		param.MasterResultType = masterResultType;
	}

	protected FileExtType GetImageFileType(string fileName)
	{
		FileExtType result = FileExtType.None;
		if (!string.IsNullOrEmpty(fileName))
		{
			string text = Path.GetExtension(fileName).ToLower();
			result = (text.Contains("tif") ? FileExtType.Tif : ((!text.Contains("cvraw")) ? ((!text.Contains("cvcie")) ? FileExtType.Tif : FileExtType.CIE) : FileExtType.Raw));
		}
		return result;
	}

	protected SMUResultData GetSMUResult(CVStartCFC start)
	{
		if (!start.Data.TryGetValue("SMUResult", out object value)) return null;

		// The request owns a snapshot. Keep the JSON path for legacy shapes and custom serialization.
		SMUResultData snapshot = null;
		if (value is SMUResultData measurement && measurement.GetType() == typeof(SMUResultData)
			&& double.IsFinite(measurement.V) && double.IsFinite(measurement.I)
			&& JsonConvert.DefaultSettings == null)
		{
			snapshot = new SMUResultData(measurement.Channel, measurement.V, measurement.I, measurement.MasterId, measurement.MasterResultType);
			if (!logger.IsDebugEnabled) return snapshot;
		}

		string text = JsonConvert.SerializeObject(snapshot ?? value);
		if (logger.IsDebugEnabled)
		{
			logger.DebugFormat("{0}", text);
		}
		return snapshot ?? JsonConvert.DeserializeObject<SMUResultData>(text);
	}
}
