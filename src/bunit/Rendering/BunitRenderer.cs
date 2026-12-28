using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Bunit.Rendering;

/// <summary>
/// Represents a bUnit <see cref="BunitRenderer"/> used to render Blazor components and fragments during bUnit tests.
/// </summary>
public sealed class BunitRenderer : Renderer
{
	private static readonly ConcurrentDictionary<Type, ConstructorInfo> ComponentActivatorCache = new();

	private readonly BunitServiceProvider services;
	private readonly List<Task> disposalTasks = [];

	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_isBatchInProgress")]
	private static extern ref bool GetIsBatchInProgressField(Renderer renderer);

	[UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SetDirectParameters")]
	private static extern void CallSetDirectParameters(ComponentState componentState, ParameterView parameters);

#if NET9_0_OR_GREATER
	private readonly Lock renderTreeUpdateLock = new();
#else
	private readonly object renderTreeUpdateLock = new();
#endif

	private readonly HashSet<int> returnedRenderedComponentIds = new();
	private readonly List<BunitRootComponent> rootComponents = new();
	private readonly ILogger<BunitRenderer> logger;
	private bool disposed;
	private TaskCompletionSource<Exception> unhandledExceptionTsc = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private Exception? capturedUnhandledException;

	/// <summary>
	/// Runs <paramref name="read"/> while no render batch can change the render tree, e.g. to generate
	/// the markup of a rendered component on demand. Re-entrant: a caller that already holds the lock,
	/// such as an <c>OnMarkupUpdated</c> handler invoked from <see cref="UpdateDisplayAsync"/>, runs directly.
	/// Returns <paramref name="fallback"/> once the renderer is disposed.
	/// </summary>
	internal T ReadRenderTree<T>(Func<T> read, T fallback)
	{
		lock (renderTreeUpdateLock)
		{
			return disposed ? fallback : read();
		}
	}

	private bool IsBatchInProgress
	{
#pragma warning disable S1144 // Unused private types or members should be removed
		get
		{
			return GetIsBatchInProgressField(this);
		}
#pragma warning restore S1144 // Unused private types or members should be removed
		set
		{
			GetIsBatchInProgressField(this) = value;
		}
	}

	/// <summary>
	/// Gets a <see cref="Task{Exception}"/>, which completes when an unhandled exception
	/// is thrown during the rendering of a component, that is caught by the renderer.
	/// </summary>
	public Task<Exception> UnhandledException => unhandledExceptionTsc.Task;

	/// <inheritdoc/>
	public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

	/// <summary>
	/// Gets the number of render cycles that has been performed.
	/// </summary>
	internal int RenderCount { get; }

#if NET9_0_OR_GREATER
	private RendererInfo? rendererInfo;

	/// <inheritdoc/>
	[SuppressMessage(
		"Design",
		"CA1065:Do not raise exceptions in unexpected locations",
		Justification = "The exception is raised to guide users."
	)]
	protected override RendererInfo RendererInfo =>
		rendererInfo ?? throw new MissingRendererInfoException();

	/// <inheritdoc/>
	public void SetRendererInfo(RendererInfo? rendererInfo)
	{
		this.rendererInfo = rendererInfo;
	}

	private readonly List<ResourceAsset> resourceAssets = [];
	private ResourceAssetCollection? resourceAssetCollection;

	/// <inheritdoc/>
	protected override ResourceAssetCollection Assets
		=> resourceAssets.Count == 0
			? ResourceAssetCollection.Empty
			: resourceAssetCollection ??= new ResourceAssetCollection(resourceAssets);

	/// <summary>
	/// Adds an asset to the <see cref="ResourceAssetCollection"/> returned by the renderers <see cref="Assets"/> property,
	/// which components rendered by this renderer can access through their <see cref="ComponentBase.Assets"/> property.
	/// </summary>
	/// <remarks>
	/// Pass a <paramref name="label"/> to map a stable asset key to its (fingerprinted) <paramref name="url"/>,
	/// i.e. <c>AddAsset("img.abc123.png", label: "img.png")</c> makes <c>Assets["img.png"]</c> return <c>img.abc123.png</c>.
	/// Adding multiple assets with the same label results in an <see cref="InvalidOperationException"/>
	/// when the <see cref="Assets"/> property is first accessed.
	/// </remarks>
	/// <param name="url">The url of the asset.</param>
	/// <param name="label">The label of the asset, used as the lookup key by the <see cref="ResourceAssetCollection"/> indexer. Pass <see langword="null"/> to add the asset without a label.</param>
	/// <param name="properties">Additional properties to associate with the asset.</param>
	[SuppressMessage("Design", "CA1054:URI-like parameters should not be strings", Justification = "Using string to align with ResourceAsset")]
	public void AddAsset(string url, string? label = null, params ResourceAssetProperty[] properties)
	{
		ArgumentException.ThrowIfNullOrEmpty(url);
		ArgumentNullException.ThrowIfNull(properties);

		var props = new List<ResourceAssetProperty>(properties.Length + 1);
		if (label is not null)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(label);
			const string labelMarker = "label";

			if (properties.Any(static property => string.Equals(property.Name, labelMarker, StringComparison.Ordinal)))
			{
				throw new ArgumentException("The label property is reserved when a label is provided.", nameof(properties));
			}

			props.Add(new ResourceAssetProperty(labelMarker, label));
		}

		props.AddRange(properties);

		resourceAssets.Add(new ResourceAsset(url, props.Count > 0 ? props : null));
		resourceAssetCollection = null;
	}
#endif

	/// <summary>
	/// Initializes a new instance of the <see cref="BunitRenderer"/> class.
	/// </summary>
	public BunitRenderer(BunitServiceProvider services, ILoggerFactory loggerFactory)
		: base(
			services,
			loggerFactory,
			new BunitComponentActivator(
				services,
				services.GetRequiredService<ComponentFactoryCollection>(),
				externalComponentActivator: null))
	{
		this.services = services;
		logger = loggerFactory.CreateLogger<BunitRenderer>();
		ElementReferenceContext = new WebElementReferenceContext(services.GetRequiredService<IJSRuntime>());
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="BunitRenderer"/> class.
	/// </summary>
	public BunitRenderer(BunitServiceProvider services, ILoggerFactory loggerFactory, IComponentActivator componentActivator)
		: base(
			services,
			loggerFactory,
			new BunitComponentActivator(
				services,
				services.GetRequiredService<ComponentFactoryCollection>(),
				componentActivator))
	{
		this.services = services;
		logger = loggerFactory.CreateLogger<BunitRenderer>();
		ElementReferenceContext = new WebElementReferenceContext(services.GetRequiredService<IJSRuntime>());
	}

	/// <summary>
	/// Renders a <typeparamref name="TComponent"/> with the parameters build with the <paramref name="parameterBuilder"/> passed to it.
	/// </summary>
	/// <typeparam name = "TComponent" > The type of component to render.</typeparam>
	/// <param name="parameterBuilder">The a builder to create parameters to pass to the component.</param>
	/// <returns>A <see cref="RenderedComponent{TComponent}"/> that provides access to the rendered component.</returns>
	public IRenderedComponent<TComponent> Render<TComponent>(Action<ComponentParameterCollectionBuilder<TComponent>>? parameterBuilder = null)
		where TComponent : IComponent
	{
		var builder = new ComponentParameterCollectionBuilder<TComponent>(parameterBuilder);
		var renderFragment = builder.Build().ToRenderFragment<TComponent>();
		var renderedComponent = RenderFragment(renderFragment);
		return renderedComponent.FindComponent<TComponent>();
	}

	/// <summary>
	/// Renders the <paramref name="renderFragment"/>.
	/// </summary>
	/// <param name="renderFragment">The <see cref="Microsoft.AspNetCore.Components.RenderFragment"/> to render.</param>
	/// <returns>A <see cref="IRenderedComponent{TComponent}"/> that provides access to the rendered <paramref name="renderFragment"/>.</returns>
	public IRenderedComponent<IComponent> RenderFragment(RenderFragment renderFragment)
		=> Render(renderFragment);

	/// <summary>
	/// Notifies the renderer that an event has occurred.
	/// </summary>
	/// <param name="eventHandlerId">The <see cref="RenderTreeFrame.AttributeEventHandlerId"/> value from the original event attribute.</param>
	/// <param name="fieldInfo">Information that the renderer can use to update the state of the existing render tree to match the UI.</param>
	/// <param name="eventArgs">Arguments to be passed to the event handler.</param>
	/// <returns>A <see cref="Task"/> which will complete once all asynchronous processing related to the event has completed.</returns>
	public new Task DispatchEventAsync(
		ulong eventHandlerId,
		EventFieldInfo fieldInfo,
		EventArgs eventArgs) => DispatchEventAsync(eventHandlerId, fieldInfo, eventArgs, ignoreUnknownEventHandlers: false);

	/// <summary>
	/// Notifies the renderer that an event has occurred.
	/// </summary>
	/// <param name="eventHandlerId">The <see cref="RenderTreeFrame.AttributeEventHandlerId"/> value from the original event attribute.</param>
	/// <param name="fieldInfo">Information that the renderer can use to update the state of the existing render tree to match the UI.</param>
	/// <param name="eventArgs">Arguments to be passed to the event handler.</param>
	/// <param name="ignoreUnknownEventHandlers">Set to true to ignore the <see cref="UnknownEventHandlerIdException"/>.</param>
	/// <returns>A <see cref="Task"/> which will complete once all asynchronous processing related to the event has completed.</returns>
	public new Task DispatchEventAsync(
		ulong eventHandlerId,
		EventFieldInfo fieldInfo,
		EventArgs eventArgs,
		bool ignoreUnknownEventHandlers)
	{
		ArgumentNullException.ThrowIfNull(fieldInfo);

		ObjectDisposedException.ThrowIf(disposed, this);

		// Calling base.DispatchEventAsync updates the render tree
		// if the event contains associated data.
		lock (renderTreeUpdateLock)
		{
			ObjectDisposedException.ThrowIf(disposed, this);

			var result = Dispatcher.InvokeAsync(() =>
			{
				ResetUnhandledException();

				try
				{
					logger.LogDispatchingEvent(eventHandlerId, fieldInfo, eventArgs);
					return base.DispatchEventAsync(eventHandlerId, fieldInfo, eventArgs);
				}
				catch (ArgumentException ex) when (string.Equals(ex.Message, $"There is no event handler associated with this event. EventId: '{eventHandlerId}'. (Parameter 'eventHandlerId')", StringComparison.Ordinal))
				{
					if (ignoreUnknownEventHandlers)
					{
						return Task.CompletedTask;
					}

					var betterExceptionMsg = new UnknownEventHandlerIdException(eventHandlerId, fieldInfo, ex);
					return Task.FromException(betterExceptionMsg);
				}
			});

			if (result.IsFaulted && result.Exception is not null)
			{
				HandleException(result.Exception);
			}

			AssertNoUnhandledExceptions();

			return result;
		}
	}

	/// <summary>
	/// Performs a depth-first search for the first <typeparamref name="TComponent"/> child component of the <paramref name="parentComponent"/>.
	/// </summary>
	/// <typeparam name="TComponent">Type of component to find.</typeparam>
	/// <param name="parentComponent">Parent component to search.</param>
	public IRenderedComponent<TComponent> FindComponent<TComponent>(IRenderedComponent<IComponent> parentComponent)
		where TComponent : IComponent
	{
		var foundComponents = FindComponents<TComponent>(parentComponent, 1);
		return foundComponents.Count == 1
			? foundComponents[0]
			: throw new ComponentNotFoundException(typeof(TComponent));
	}

	/// <summary>
	/// Performs a depth-first search for all <typeparamref name="TComponent"/> child components of the <paramref name="parentComponent"/>.
	/// </summary>
	/// <typeparam name="TComponent">Type of components to find.</typeparam>
	/// <param name="parentComponent">Parent component to search.</param>
	public IReadOnlyList<IRenderedComponent<TComponent>> FindComponents<TComponent>(IRenderedComponent<IComponent> parentComponent)
		where TComponent : IComponent
		=> FindComponents<TComponent>(parentComponent, int.MaxValue);

	/// <summary>
	/// Disposes all components rendered by the <see cref="BunitRenderer" />.
	/// </summary>
	public Task DisposeComponents()
	{
		ObjectDisposedException.ThrowIf(disposed, this);

		return Dispatcher.InvokeAsync(async () =>
		{
			ResetUnhandledException();

			var roots = rootComponents.ToArray();
			rootComponents.Clear();

			foreach (var root in roots)
			{
				root.Detach();
			}

			await Task.WhenAll(disposalTasks.ToArray()).ConfigureAwait(false);
		});
	}

	/// <inheritdoc/>
	protected override ComponentState CreateComponentState(int componentId, IComponent component, ComponentState? parentComponentState)
	{
		ArgumentNullException.ThrowIfNull(component);

		var TComponent = component.GetType();
		var renderedComponentType = typeof(RenderedComponent<>).MakeGenericType(TComponent);
		var renderedComponent = CreateComponentInstance();

		Debug.Assert(renderedComponent is not null);

		return (ComponentState)renderedComponent;

		object CreateComponentInstance()
		{
			var constructorInfo = ComponentActivatorCache.GetOrAdd(renderedComponentType, type
				=> type.GetConstructor(
			[
				typeof(BunitRenderer),
				typeof(int),
				typeof(IComponent),
				typeof(IServiceProvider),
				typeof(ComponentState)
			])!);

			Debug.Assert(constructorInfo is not null);

			return constructorInfo.Invoke([this, componentId, component, services, parentComponentState]);
		}
	}

	/// <inheritdoc/>
	protected override IComponent ResolveComponentForRenderMode(Type componentType, int? parentComponentId,
		IComponentActivator componentActivator, IComponentRenderMode renderMode)

	{
		ArgumentNullException.ThrowIfNull(componentActivator);
		return componentActivator.CreateInstance(componentType);
	}

#if NET9_0_OR_GREATER
	/// <inheritdoc/>
	protected override IComponentRenderMode? GetComponentRenderMode(IComponent component)
	{
		ArgumentNullException.ThrowIfNull(component);

		// Search from the current component all the way up the render tree.
		// All components must have the same render mode specified (or none at all).
		// Return the render mode that is found after checking the full tree.
		return GetAndValidateRenderMode(component, childRenderMode: null);

		IComponentRenderMode? GetAndValidateRenderMode(
			IComponent component,
			IComponentRenderMode? childRenderMode
		)
		{
			var componentState = GetComponentState(component);
			var renderMode = GetRenderModeForComponent(componentState);

			if (
				childRenderMode is not null
				&& renderMode is not null
				&& childRenderMode != renderMode
			)
			{
				throw new RenderModeMisMatchException();
			}

			return componentState.ParentComponentState is null
				? renderMode ?? childRenderMode
				: GetAndValidateRenderMode(
					componentState.ParentComponentState.Component,
					renderMode ?? childRenderMode
				);
		}

		IComponentRenderMode? GetRenderModeForComponent(ComponentState componentState)
		{
			var renderModeAttribute = componentState.Component
				.GetType()
				.GetCustomAttribute<RenderModeAttribute>();
			if (renderModeAttribute is { Mode: not null })
			{
				return renderModeAttribute.Mode;
			}

			if (componentState.ParentComponentState is not null)
			{
				var parentFrames = GetCurrentRenderTreeFrames(
					componentState.ParentComponentState.ComponentId
				);
				var foundComponentStart = false;
				for (var i = 0; i < parentFrames.Count; i++)
				{
					ref var frame = ref parentFrames.Array[i];

					if (frame.FrameType is RenderTreeFrameType.Component)
					{
						foundComponentStart = frame.ComponentId == componentState.ComponentId;
					}
					else if (
						foundComponentStart
						&& frame.FrameType is RenderTreeFrameType.ComponentRenderMode
					)
					{
						return frame.ComponentRenderMode;
					}
				}
			}

			return null;
		}
	}
#endif

	/// <inheritdoc/>
	protected override void AddPendingTask(ComponentState? componentState, Task task)
	{
		if (componentState is null)
		{
			ArgumentNullException.ThrowIfNull(task);
			disposalTasks.RemoveAll(static t => t.IsCompleted);
			disposalTasks.Add(task);
		}

		base.AddPendingTask(componentState, task);
	}

	internal Task SetDirectParametersAsync<TComponent>(IRenderedComponent<TComponent> renderedComponent, ParameterView parameters)
		where TComponent : IComponent
	{
		ObjectDisposedException.ThrowIf(disposed, this);

		var result = Dispatcher.InvokeAsync(() =>
		{
			try
			{
				IsBatchInProgress = true;
				SetDirectParametersViaComponentState(this, renderedComponent.ComponentId, parameters);
			}
			catch (TargetInvocationException ex) when (ex.InnerException is not null)
			{
				throw ex.InnerException;
			}
			finally
			{
				IsBatchInProgress = false;
			}

			ProcessPendingRender();
		});

		if (result.IsFaulted && result.Exception is not null)
		{
			HandleException(result.Exception);
		}

		AssertNoUnhandledExceptions();

		return result;

		static void SetDirectParametersViaComponentState(BunitRenderer renderer, int componentId, in ParameterView parameters)
		{
			var componentState = renderer.GetComponentState(componentId);
			CallSetDirectParameters(componentState, parameters);
		}
	}

	/// <inheritdoc/>
	protected override void ProcessPendingRender()
	{
		if (disposed)
		{
			logger.LogRenderCycleActiveAfterDispose();
			return;
		}

		// Blocks updates to the renderers internal render tree
		// while the render tree is being read elsewhere.
		// base.ProcessPendingRender calls UpdateDisplayAsync,
		// so there is no need to lock in that method.
		lock (renderTreeUpdateLock)
		{
			if (disposed)
			{
				logger.LogRenderCycleActiveAfterDispose();
				return;
			}

			base.ProcessPendingRender();
		}
	}

	/// <inheritdoc/>
	protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
	{
		var disposedComponentIds = new HashSet<int>();
		for (var i = 0; i < renderBatch.DisposedComponentIDs.Count; i++)
		{
			var id = renderBatch.DisposedComponentIDs.Array[i];
			disposedComponentIds.Add(id);
			returnedRenderedComponentIds.Remove(id);
		}

		// A component is updated once per batch in which it, or one of its descendants,
		// rendered. The components are collected with ancestors before their descendants,
		// walking the batch backwards, and are notified in reverse: descendants before
		// their ancestors, and otherwise in the order of the batch.
		var updates = new List<ComponentState>(renderBatch.UpdatedComponents.Count);
		var hasChangesByComponentId = new Dictionary<int, bool>(renderBatch.UpdatedComponents.Count);
		for (var i = renderBatch.UpdatedComponents.Count - 1; i >= 0; i--)
		{
			var diff = renderBatch.UpdatedComponents.Array[i];

			if (disposedComponentIds.Contains(diff.ComponentId))
			{
				continue;
			}

			var hasChanges = diff.Edits.Count > 0;
			var firstAdded = updates.Count;
			for (var componentState = GetComponentState(diff.ComponentId); componentState is not null; componentState = componentState.ParentComponentState)
			{
				if (!hasChangesByComponentId.TryGetValue(componentState.ComponentId, out var hasKnownChanges))
				{
					updates.Add(componentState);
				}
				else if (hasKnownChanges || !hasChanges)
				{
					// The ancestors are collected too, with at least the same changes.
					break;
				}

				hasChangesByComponentId[componentState.ComponentId] = hasChanges;
			}

			updates.Reverse(firstAdded, updates.Count - firstAdded);
		}

		// The state of all components is updated before any event is raised, and
		// OnMarkupUpdated is raised before OnAfterRender, so an event handler never
		// sees another component of the batch in the state it had before the batch.
		foreach (var componentState in updates)
		{
			((IRenderedComponent)componentState).UpdateState(hasRendered: true, HasMarkupChanges(componentState));
		}

		for (var i = updates.Count - 1; i >= 0; i--)
		{
			if (HasMarkupChanges(updates[i]))
			{
				((IRenderedComponent)updates[i]).RaiseMarkupUpdated();
			}
		}

		for (var i = updates.Count - 1; i >= 0; i--)
		{
			((IRenderedComponent)updates[i]).RaiseAfterRender();
		}

		return Task.CompletedTask;

		bool HasMarkupChanges(ComponentState componentState)
			=> hasChangesByComponentId[componentState.ComponentId]
				&& returnedRenderedComponentIds.Contains(componentState.ComponentId);
	}

	/// <inheritdoc/>
	internal new ArrayRange<RenderTreeFrame> GetCurrentRenderTreeFrames(int componentId)
		=> base.GetCurrentRenderTreeFrames(componentId);

	/// <inheritdoc/>
	protected override void Dispose(bool disposing)
	{
		if (disposed)
			return;

		lock (renderTreeUpdateLock)
		{
			if (disposed)
				return;

			disposed = true;

			if (disposing)
			{
				returnedRenderedComponentIds.Clear();
				unhandledExceptionTsc.TrySetCanceled();
			}

			Dispatcher.InvokeAsync(() => base.Dispose(disposing));
		}
	}

	private IRenderedComponent<BunitRootComponent> Render(RenderFragment renderFragment)
	{
		ObjectDisposedException.ThrowIf(disposed, this);

		var renderTask = Dispatcher.InvokeAsync(() =>
		{
			ResetUnhandledException();

			var root = new BunitRootComponent(renderFragment);
			var rootComponentId = AssignRootComponentId(root);
			returnedRenderedComponentIds.Add(rootComponentId);
			rootComponents.Add(root);
			root.Render();
			return rootComponentId;
		});

		int componentId = -1;

		if (!renderTask.IsCompleted)
		{
			logger.LogAsyncInitialRender();
			componentId = renderTask.GetAwaiter().GetResult();
		}
		else
		{
			componentId = renderTask.Result;
		}

		var result = GetRenderedComponent<BunitRootComponent>(componentId);

		logger.LogInitialRenderCompleted(result.ComponentId);

		AssertNoUnhandledExceptions();

		return result;
	}

	private List<IRenderedComponent<TComponent>> FindComponents<TComponent>(IRenderedComponent<IComponent> parentComponent, int resultLimit)
		where TComponent : IComponent
	{
		ArgumentNullException.ThrowIfNull(parentComponent);
		ObjectDisposedException.ThrowIf(disposed, this);

		var result = resultLimit == int.MaxValue
			? new List<IRenderedComponent<TComponent>>()
			: new List<IRenderedComponent<TComponent>>(resultLimit);

		// Blocks the renderer from changing the render tree
		// while this method searches through it.
		lock (renderTreeUpdateLock)
		{
			ObjectDisposedException.ThrowIf(disposed, this);
			FindComponentsInRenderTree(parentComponent.ComponentId);
			foreach (var rc in result)
			{
				((IRenderedComponent)rc).UpdateState(hasRendered: false, isMarkupGenerationRequired: true);
				((IRenderedComponent)rc).RaiseMarkupUpdated();
			}
		}

		return result;

		void FindComponentsInRenderTree(int componentId)
		{
			var frames = GetCurrentRenderTreeFrames(componentId);

			for (var i = 0; i < frames.Count; i++)
			{
				ref var frame = ref frames.Array[i];
				if (frame.FrameType == RenderTreeFrameType.Component && frame.Component is not null)
				{
					if (frame.Component is TComponent)
					{
						result.Add(GetRenderedComponent<TComponent>(frame.ComponentId));

						if (result.Count == resultLimit)
							return;
					}

					FindComponentsInRenderTree(frame.ComponentId);

					if (result.Count == resultLimit)
						return;
				}
			}
		}
	}

	private IRenderedComponent<TComponent> GetRenderedComponent<TComponent>(int componentId)
		where TComponent : IComponent
	{
		var result = GetComponentState(componentId);
		returnedRenderedComponentIds.Add(result.ComponentId);
		return (IRenderedComponent<TComponent>)result;
	}

	/// <inheritdoc/>
	protected override void HandleException(Exception exception)
	{
		ArgumentNullException.ThrowIfNull(exception);

		if (disposed)
			return;

		logger.LogUnhandledException(exception);

		capturedUnhandledException = exception;

		if (!unhandledExceptionTsc.TrySetResult(capturedUnhandledException))
		{
			unhandledExceptionTsc = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
			unhandledExceptionTsc.SetResult(capturedUnhandledException);
		}
	}

	private void ResetUnhandledException()
	{
		capturedUnhandledException = null;

		if (unhandledExceptionTsc.Task.IsCompleted)
			unhandledExceptionTsc = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	private void AssertNoUnhandledExceptions()
	{
		// Ensure we are not throwing an exception while a render is ongoing.
		// This could lead to the renderer being disposed which could lead to
		// tests failing that should not be failing.
		lock (renderTreeUpdateLock)
		{
			if (disposed)
				return;

			if (capturedUnhandledException is { } unhandled)
			{
				capturedUnhandledException = null;

				if (unhandled is AggregateException { InnerExceptions.Count: 1 } aggregateException)
				{
					ExceptionDispatchInfo.Capture(aggregateException.InnerExceptions[0]).Throw();
				}
				else
				{
					ExceptionDispatchInfo.Capture(unhandled).Throw();
				}
			}
		}
	}
}
