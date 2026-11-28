using System;

namespace ST.Library.UI.NodeEditor;

public class STNodeOptionEventArgs : EventArgs
{
	private STNodeOption _TargetOption;

	private ConnectionStatus _Status;

	private bool _IsSponsor;

	public STNodeOption TargetOption => _TargetOption;

	/// <summary>The data reference captured for this event.</summary>
	public object Data { get; }

	public ConnectionStatus Status
	{
		get
		{
			return _Status;
		}
		internal set
		{
			_Status = value;
		}
	}

	public bool IsSponsor => _IsSponsor;

	public STNodeOptionEventArgs(bool isSponsor, STNodeOption opTarget, ConnectionStatus cr)
		: this(isSponsor, opTarget, cr, opTarget?.Data)
	{
	}

	internal STNodeOptionEventArgs(bool isSponsor, STNodeOption opTarget, ConnectionStatus cr, object data)
	{
		_IsSponsor = isSponsor;
		_TargetOption = opTarget;
		_Status = cr;
		Data = data;
	}
}
